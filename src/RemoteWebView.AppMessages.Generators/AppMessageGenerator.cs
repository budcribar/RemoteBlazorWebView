using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}

namespace PeakSWC.RemoteWebView.AppMessages.Generators
{
    /// <summary>
    /// For an interface marked [AppMessageContract(typeof(SomeJsonContext))], writes:
    /// <list type="bullet">
    /// <item>a client that implements the interface by sending each call as an app message (<c>IAppMessageSender</c>), for callers;</item>
    /// <item>a static class with each message's wire name and, when the project references RemoteWebView, a <c>Map…</c> extension
    /// that answers the messages with an implementation of the interface (<c>AppMessageHandlers</c>), for the app;</item>
    /// <item>once per project that has the AppMessageIPC gRPC client (from webview.proto), <c>GrpcAppMessageSender</c>.</item>
    /// </list>
    /// The attributes, <c>IAppMessageSender</c>, <c>AppMessageResult</c> and <c>AppMessageFailedException</c> are added to every
    /// project that uses the generator, so the contract file can be shared between an app and its callers as is.
    /// </summary>
    [Generator(LanguageNames.CSharp)]
    public sealed class AppMessageGenerator : IIncrementalGenerator
    {
        private const string Ns = "PeakSWC.RemoteWebView.AppMessages";
        private const string ContractAttribute = Ns + ".AppMessageContractAttribute";
        private const string MessageAttribute = Ns + ".AppMessageAttribute";
        private const string G = "global::" + Ns;
        private const string HandlersType = "PeakSWC.RemoteWebView.AppMessageHandlers";
        private const string GrpcClientType = "PeakSWC.RemoteWebView.AppMessageIPC+AppMessageIPCClient";
        private const string JsonContextBase = "System.Text.Json.Serialization.JsonSerializerContext";
        private const string JsonSerializableAttribute = "System.Text.Json.Serialization.JsonSerializableAttribute";
        private const string Category = "AppMessages";

        internal static readonly DiagnosticDescriptor BadContract = new(
            "RBWAM001", "Contract must be a non-generic top-level interface",
            "'{0}' must be a non-generic interface that isn't nested in a type, for [AppMessageContract]",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        internal static readonly DiagnosticDescriptor BadMember = new(
            "RBWAM002", "Member can't be in an app message contract",
            "'{0}' can't be in an app message contract: every member must be a method marked [AppMessage(name, version)] shaped Task<TReply> Name(TRequest request, CancellationToken cancellationToken)",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        internal static readonly DiagnosticDescriptor BadName = new(
            "RBWAM003", "App message name or version is not valid",
            "'{0}' has an app message name '{1}' and version {2}: a name is 1 to 100 letters, digits, '.', '-' or '_', and a version is 1 or more",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        internal static readonly DiagnosticDescriptor Duplicate = new(
            "RBWAM004", "Two methods use the same app message name and version",
            "'{0}' uses '{1}', which another method in this contract already uses",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        internal static readonly DiagnosticDescriptor BadJsonContext = new(
            "RBWAM005", "The JSON context must be a JsonSerializerContext",
            "[AppMessageContract] on '{0}' needs typeof a class that derives from JsonSerializerContext (a [JsonSerializable] context)",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        internal static readonly DiagnosticDescriptor MissingJsonType = new(
            "RBWAM006", "A request or reply type is missing from the JSON context",
            "'{0}' is used by '{1}' but '{2}' has no [JsonSerializable(typeof({0}))]",
            Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat;

        internal sealed record Message(string Method, string WireName, string Request, string Reply, string RequestParameter, string TokenParameter);
        internal sealed record Problem(DiagnosticDescriptor Descriptor, Location? Location, string[] Args);

        internal sealed record Contract(
            string? Namespace, string Interface, string BaseName, string JsonContext,
            ImmutableArray<Message> Messages, ImmutableArray<Problem> Problems)
        {
            // Locations and arrays: compare by content so incremental caching works.
            public bool Equals(Contract? other) => other is not null && Namespace == other.Namespace && Interface == other.Interface &&
                BaseName == other.BaseName && JsonContext == other.JsonContext && Messages.SequenceEqual(other.Messages) &&
                Problems.Select(Key).SequenceEqual(other.Problems.Select(Key));

            public override int GetHashCode() => (Namespace, Interface, BaseName, Messages.Length).GetHashCode();

            private static string Key(Problem p) => p.Descriptor.Id + "|" + string.Join("|", p.Args) + "|" + p.Location;
        }

        internal sealed record Reach(bool Handlers, bool GrpcClient);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            context.RegisterPostInitializationOutput(c => c.AddSource("PeakSWC.RemoteWebView.AppMessages.g.cs", SourceText.From(Support, Encoding.UTF8)));

            var contracts = context.SyntaxProvider.ForAttributeWithMetadataName(ContractAttribute,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (ctx, _) => Read((INamedTypeSymbol)ctx.TargetSymbol, ctx.Attributes[0]));

            var reach = context.CompilationProvider.Select(static (compilation, _) =>
                new Reach(Reachable(compilation, HandlersType), Reachable(compilation, GrpcClientType)));

            context.RegisterSourceOutput(contracts.Combine(reach), static (spc, pair) => Emit(spc, pair.Left, pair.Right));
            context.RegisterSourceOutput(reach, static (spc, r) =>
            {
                if (r.GrpcClient)
                    spc.AddSource("PeakSWC.RemoteWebView.AppMessages.GrpcAppMessageSender.g.cs", SourceText.From(GrpcSender, Encoding.UTF8));
            });
        }

        /// <summary>The type exists and generated code can name it with global:: (not only through an extern alias).</summary>
        private static bool Reachable(Compilation compilation, string metadataName)
        {
            var type = compilation.GetTypeByMetadataName(metadataName);
            if (type is null)
                return false;
            if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly))
                return true;
            var reference = compilation.GetMetadataReference(type.ContainingAssembly);
            return reference is null || reference.Properties.Aliases.IsDefaultOrEmpty || reference.Properties.Aliases.Contains("global");
        }

        internal static Contract Read(INamedTypeSymbol type, AttributeData attribute)
        {
            var problems = ImmutableArray.CreateBuilder<Problem>();
            var location = type.Locations.FirstOrDefault();
            var display = type.ToDisplayString();
            if (type.Arity > 0 || type.ContainingType is not null)
                problems.Add(new Problem(BadContract, location, new[] { display }));

            var baseName = type.Name.Length > 1 && type.Name[0] == 'I' && char.IsUpper(type.Name[1]) ? type.Name.Substring(1) : type.Name;

            // The JSON context and the types it lists.
            var context = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as INamedTypeSymbol : null;
            var listed = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (context is null || !DerivesFrom(context, JsonContextBase))
            {
                problems.Add(new Problem(BadJsonContext, location, new[] { display }));
                context = null;
            }
            else
            {
                foreach (var a in context.GetAttributes())
                {
                    if (a.AttributeClass?.ToDisplayString() == JsonSerializableAttribute && a.ConstructorArguments.Length > 0 && a.ConstructorArguments[0].Value is ITypeSymbol t)
                        listed.Add(t.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
                }
            }

            var messages = ImmutableArray.CreateBuilder<Message>();
            var wireNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in new[] { type }.Concat(type.AllInterfaces).SelectMany(t => t.GetMembers()))
            {
                if (member.IsStatic)
                    continue;
                if (member is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.EventRaise })
                    continue;
                var memberLocation = member.Locations.FirstOrDefault() ?? location;
                var memberDisplay = member.ToDisplayString();

                var marker = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == MessageAttribute);
                if (member is not IMethodSymbol m || marker is null || !IsMessageShape(m, out var request, out var reply))
                {
                    problems.Add(new Problem(BadMember, memberLocation, new[] { memberDisplay }));
                    continue;
                }

                var name = marker.ConstructorArguments.Length > 0 ? marker.ConstructorArguments[0].Value as string : null;
                var version = marker.ConstructorArguments.Length > 1 && marker.ConstructorArguments[1].Value is int v ? v : 0;
                if (!IsValidName(name) || version < 1)
                {
                    problems.Add(new Problem(BadName, memberLocation, new[] { memberDisplay, name ?? "", version.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
                    continue;
                }
                var wireName = name + "@" + version.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!wireNames.Add(wireName))
                {
                    problems.Add(new Problem(Duplicate, memberLocation, new[] { memberDisplay, wireName }));
                    continue;
                }

                if (context is not null)
                {
                    foreach (var t in new[] { request, reply }.Distinct<ITypeSymbol>(SymbolEqualityComparer.Default))
                    {
                        if (!listed.Contains(t.WithNullableAnnotation(NullableAnnotation.NotAnnotated)))
                            problems.Add(new Problem(MissingJsonType, memberLocation, new[] { t.ToDisplayString(), memberDisplay, context.ToDisplayString() }));
                    }
                }

                messages.Add(new Message(m.Name, wireName,
                    request.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat),
                    reply.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat),
                    m.Parameters[0].Name, m.Parameters[1].Name));
            }

            return new Contract(type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString(),
                type.ToDisplayString(TypeFormat), baseName, context?.ToDisplayString(TypeFormat) ?? "",
                messages.ToImmutable(), problems.ToImmutable());
        }

        private static bool DerivesFrom(INamedTypeSymbol type, string baseName)
        {
            for (var t = type.BaseType; t is not null; t = t.BaseType)
            {
                if (t.ToDisplayString() == baseName)
                    return true;
            }
            return false;
        }

        /// <summary>Task&lt;TReply&gt; Name(TRequest request, CancellationToken cancellationToken), not generic, no ref parameters.</summary>
        private static bool IsMessageShape(IMethodSymbol m, out ITypeSymbol request, out ITypeSymbol reply)
        {
            request = reply = null!;
            if (m.MethodKind != MethodKind.Ordinary || m.Arity != 0 || m.Parameters.Length != 2 || m.Parameters.Any(p => p.RefKind != RefKind.None))
                return false;
            if (m.Parameters[1].Type.ToDisplayString() != "System.Threading.CancellationToken")
                return false;
            if (m.ReturnType is not INamedTypeSymbol { IsGenericType: true } task || task.ConstructedFrom.ToDisplayString() != "System.Threading.Tasks.Task<TResult>")
                return false;
            request = m.Parameters[0].Type;
            reply = task.TypeArguments[0];
            return request.TypeKind != TypeKind.Pointer && reply.TypeKind != TypeKind.Pointer;
        }

        internal static bool IsValidName(string? name)
        {
            if (string.IsNullOrEmpty(name) || name!.Length > 100)
                return false;
            foreach (var c in name)
            {
                var ok = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '-' or '_';
                if (!ok)
                    return false;
            }
            return true;
        }

        private static void Emit(SourceProductionContext spc, Contract c, Reach reach)
        {
            foreach (var p in c.Problems)
                spc.ReportDiagnostic(Diagnostic.Create(p.Descriptor, p.Location, p.Args));
            if (c.Problems.Length > 0)
                return;
            var prefix = c.Namespace is null ? "" : c.Namespace + ".";
            spc.AddSource($"{prefix}{c.BaseName}Client.g.cs", SourceText.From(Client(c), Encoding.UTF8));
            spc.AddSource($"{prefix}{c.BaseName}Messages.g.cs", SourceText.From(Messages(c, reach.Handlers), Encoding.UTF8));
        }

        private const string GeneratedCode = "[global::System.CodeDom.Compiler.GeneratedCode(\"PeakSWC.RemoteWebView.AppMessages\", \"1.0\")]";

        private static StringBuilder Start(Contract c)
        {
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/> by PeakSWC.RemoteWebView.AppMessages from [AppMessageContract]");
            sb.AppendLine("#nullable enable");
            sb.AppendLine("#pragma warning disable CS1591");
            sb.AppendLine();
            if (c.Namespace is not null)
                sb.AppendLine($"namespace {c.Namespace};").AppendLine();
            return sb;
        }

        private static string Info(Contract c, string type) =>
            $"((global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{type}>){c.JsonContext}.Default.GetTypeInfo(typeof({type}))!)";

        internal static string Client(Contract c)
        {
            var sb = Start(c);
            sb.AppendLine($"/// <summary>Calls an app that answers <see cref=\"{c.Interface}\"/>: each method sends one app message and returns the app's reply.");
            sb.AppendLine($"/// A message the app refuses or can't answer throws <see cref=\"{G}.AppMessageFailedException\"/>.</summary>");
            sb.AppendLine(GeneratedCode);
            sb.AppendLine($"internal sealed partial class {c.BaseName}Client : {c.Interface}");
            sb.AppendLine("{");
            sb.AppendLine($"    private readonly {G}.IAppMessageSender _sender;");
            sb.AppendLine();
            sb.AppendLine($"    public {c.BaseName}Client({G}.IAppMessageSender sender) => _sender = sender ?? throw new global::System.ArgumentNullException(nameof(sender));");
            foreach (var m in c.Messages)
            {
                sb.AppendLine();
                sb.AppendLine($"    public async global::System.Threading.Tasks.Task<{m.Reply}> {m.Method}({m.Request} @{m.RequestParameter}, global::System.Threading.CancellationToken @{m.TokenParameter})");
                sb.AppendLine("    {");
                sb.AppendLine($"        var payload = global::System.Text.Json.JsonSerializer.Serialize(@{m.RequestParameter}, {Info(c, m.Request)});");
                sb.AppendLine($"        var result = await _sender.SendAsync(\"{m.WireName}\", payload, @{m.TokenParameter}).ConfigureAwait(false);");
                sb.AppendLine("        if (!result.Ok)");
                sb.AppendLine($"            throw new {G}.AppMessageFailedException(\"{m.WireName}\", result.Error, result.Message);");
                sb.AppendLine($"        return global::System.Text.Json.JsonSerializer.Deserialize(result.Payload.Length == 0 ? \"null\" : result.Payload, {Info(c, m.Reply)})!;");
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal static string Messages(Contract c, bool handlers)
        {
            var sb = Start(c);
            sb.AppendLine($"/// <summary>The app message names of <see cref=\"{c.Interface}\"/>{(handlers ? ", and the wiring that answers them in the app" : "")}.</summary>");
            sb.AppendLine(GeneratedCode);
            sb.AppendLine($"internal static partial class {c.BaseName}Messages");
            sb.AppendLine("{");
            foreach (var m in c.Messages)
                sb.AppendLine($"    public const string {m.Method} = \"{m.WireName}\";");
            sb.AppendLine();
            sb.AppendLine("    /// <summary>Every name in the contract.</summary>");
            sb.AppendLine($"    public static global::System.Collections.Generic.IReadOnlyList<string> AllNames {{ get; }} = new[] {{ {string.Join(", ", c.Messages.Select(m => "\"" + m.WireName + "\""))} }};");
            if (handlers)
            {
                sb.AppendLine();
                sb.AppendLine($"    /// <summary>Answers every message of <see cref=\"{c.Interface}\"/> with <paramref name=\"implementation\"/>. Replaces earlier handlers for those names.</summary>");
                sb.AppendLine($"    public static void Map{c.BaseName}(this global::{HandlersType} handlers, {c.Interface} implementation)");
                sb.AppendLine("    {");
                sb.AppendLine("        if (handlers is null) throw new global::System.ArgumentNullException(nameof(handlers));");
                sb.AppendLine("        if (implementation is null) throw new global::System.ArgumentNullException(nameof(implementation));");
                foreach (var m in c.Messages)
                {
                    sb.AppendLine($"        handlers.Handle<{m.Request}, {m.Reply}>({m.Method}, async (request, context) =>");
                    sb.AppendLine("        {");
                    sb.AppendLine("            if (request is null)");
                    sb.AppendLine("                throw new global::PeakSWC.RemoteWebView.AppMessageException(\"invalid_argument\", \"A request is required.\");");
                    sb.AppendLine($"            return await implementation.{m.Method}(request, context.Cancelled).ConfigureAwait(false);");
                    sb.AppendLine($"        }}, {Info(c, m.Request)}, {Info(c, m.Reply)});");
                }
                sb.AppendLine("    }");
            }
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal const string Support = """
// <auto-generated/> by PeakSWC.RemoteWebView.AppMessages
#nullable enable
#pragma warning disable CS1591

namespace PeakSWC.RemoteWebView.AppMessages
{
    /// <summary>
    /// Marks an interface whose methods are app messages: the generator writes a client for callers and, in an app that references
    /// RemoteWebView, a Map extension that answers them. Requests and replies are JSON through <paramref name="jsonContext"/>.
    /// </summary>
    [global::System.AttributeUsage(global::System.AttributeTargets.Interface, Inherited = false)]
    [global::System.CodeDom.Compiler.GeneratedCode("PeakSWC.RemoteWebView.AppMessages", "1.0")]
    internal sealed class AppMessageContractAttribute : global::System.Attribute
    {
        /// <param name="jsonContext">A JsonSerializerContext with [JsonSerializable] for every request and reply type.</param>
        public AppMessageContractAttribute(global::System.Type jsonContext) => JsonContext = jsonContext;
        public global::System.Type JsonContext { get; }
    }

    /// <summary>The message a contract method sends: its name and version travel as "name@version".</summary>
    [global::System.AttributeUsage(global::System.AttributeTargets.Method, Inherited = false)]
    [global::System.CodeDom.Compiler.GeneratedCode("PeakSWC.RemoteWebView.AppMessages", "1.0")]
    internal sealed class AppMessageAttribute : global::System.Attribute
    {
        public AppMessageAttribute(string name, int version)
        {
            Name = name;
            Version = version;
        }
        public string Name { get; }
        public int Version { get; }
    }

    /// <summary>What came back for one app message.</summary>
    [global::System.CodeDom.Compiler.GeneratedCode("PeakSWC.RemoteWebView.AppMessages", "1.0")]
    internal sealed class AppMessageResult
    {
        public AppMessageResult(bool ok, string payload, string error, string message)
        {
            Ok = ok;
            Payload = payload ?? "";
            Error = error ?? "";
            Message = message ?? "";
        }
        public bool Ok { get; }
        /// <summary>The handler's JSON when <see cref="Ok"/>.</summary>
        public string Payload { get; }
        /// <summary>An error code when not <see cref="Ok"/> (unknown_command, handler_failed, timeout, app_disconnected, ...).</summary>
        public string Error { get; }
        public string Message { get; }
    }

    /// <summary>Sends one app message to an app and waits for its reply (GrpcAppMessageSender goes through the relay).</summary>
    internal interface IAppMessageSender
    {
        global::System.Threading.Tasks.Task<AppMessageResult> SendAsync(string name, string payload, global::System.Threading.CancellationToken cancellationToken);
    }

    /// <summary>The app refused or couldn't answer a message: <see cref="Code"/> says why.</summary>
    [global::System.CodeDom.Compiler.GeneratedCode("PeakSWC.RemoteWebView.AppMessages", "1.0")]
    internal sealed class AppMessageFailedException : global::System.Exception
    {
        public AppMessageFailedException(string messageName, string code, string message)
            : base(string.IsNullOrEmpty(message) ? messageName + " failed: " + code : message)
        {
            MessageName = messageName;
            Code = code ?? "";
        }
        /// <summary>The message that failed ("checks.run@1").</summary>
        public string MessageName { get; }
        /// <summary>The error code (unknown_command, handler_failed, timeout, app_disconnected, not_allowed, or one the app chose such as busy).</summary>
        public string Code { get; }
    }
}
""";

        internal const string GrpcSender = """
// <auto-generated/> by PeakSWC.RemoteWebView.AppMessages
#nullable enable
#pragma warning disable CS1591

namespace PeakSWC.RemoteWebView.AppMessages
{
    /// <summary>Sends app messages to one session's app through the relay (AppMessageIPC.Send).</summary>
    [global::System.CodeDom.Compiler.GeneratedCode("PeakSWC.RemoteWebView.AppMessages", "1.0")]
    internal sealed class GrpcAppMessageSender : IAppMessageSender
    {
        private readonly global::PeakSWC.RemoteWebView.AppMessageIPC.AppMessageIPCClient _client;
        private readonly string _sessionId;
        private readonly uint _timeoutMs;
        private readonly global::System.Func<global::Grpc.Core.Metadata?>? _headers;

        /// <param name="client">A client on a channel to the relay.</param>
        /// <param name="sessionId">The app's session id.</param>
        /// <param name="timeoutMs">How long the relay waits for each reply; 0 = the relay's default.</param>
        /// <param name="headers">Headers for each call (for example the caller's sign-in), or null.</param>
        public GrpcAppMessageSender(global::PeakSWC.RemoteWebView.AppMessageIPC.AppMessageIPCClient client, string sessionId, uint timeoutMs = 0, global::System.Func<global::Grpc.Core.Metadata?>? headers = null)
        {
            _client = client ?? throw new global::System.ArgumentNullException(nameof(client));
            _sessionId = sessionId ?? throw new global::System.ArgumentNullException(nameof(sessionId));
            _timeoutMs = timeoutMs;
            _headers = headers;
        }

        public async global::System.Threading.Tasks.Task<AppMessageResult> SendAsync(string name, string payload, global::System.Threading.CancellationToken cancellationToken)
        {
            var request = new global::PeakSWC.RemoteWebView.AppMessageRequest { Id = _sessionId, Name = name, Payload = payload ?? "", TimeoutMs = _timeoutMs };
            var reply = await _client.SendAsync(request, _headers?.Invoke(), cancellationToken: cancellationToken).ConfigureAwait(false);
            return new AppMessageResult(reply.Ok, reply.Payload, reply.Error, reply.Message);
        }
    }
}
""";
    }
}
