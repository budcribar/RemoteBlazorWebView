using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PeakSWC.RemoteWebView.AppMessages.Generators;

namespace RemoteWebView.AppMessages.Tests;

/// <summary>Contract mistakes are build errors, not run-time surprises.</summary>
public class GeneratorDiagnosticsTests
{
    private const string Header = """
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PeakSWC.RemoteWebView.AppMessages;
namespace Demo;
public record Req(string A);
public record Rep(int B);
[JsonSerializable(typeof(Req))]
[JsonSerializable(typeof(Rep))]
public partial class Json : JsonSerializerContext { }

""";

    /// <summary>Runs the generator over <paramref name="contract"/>, with the framework only (no RemoteWebView, no gRPC client).</summary>
    private static (string[] Ids, string[] Generated, string Text) Run(string contract)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => !Path.GetFileName(p).StartsWith("PeakSWC.", StringComparison.Ordinal))
            .Select(p => MetadataReference.CreateFromFile(p));
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create("Demo", [CSharpSyntaxTree.ParseText(Header + contract, parse)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new AppMessageGenerator().AsSourceGenerator()], parseOptions: parse);
        driver = driver.RunGenerators(compilation);
        var result = driver.GetRunResult();
        return (result.Diagnostics.Select(d => d.Id).ToArray(), result.GeneratedTrees.Select(t => Path.GetFileName(t.FilePath)).ToArray(),
            string.Join("\n", result.GeneratedTrees.Select(t => t.ToString())));
    }

    [Fact]
    public void A_good_contract_gets_a_client_and_names_but_no_Map_without_RemoteWebView()
    {
        var (ids, generated, text) = Run("""
[AppMessageContract(typeof(Json))]
public interface IShop { [AppMessage("shop.get", 1)] Task<Rep> GetAsync(Req request, CancellationToken cancellationToken); }
""");
        Assert.Empty(ids);
        Assert.Contains("Demo.ShopClient.g.cs", generated);
        Assert.Contains("Demo.ShopMessages.g.cs", generated);
        Assert.Contains("public const string GetAsync = \"shop.get@1\";", text);
        Assert.DoesNotContain("MapShop", text);
        Assert.DoesNotContain(generated, g => g.Contains("GrpcAppMessageSender"));
    }

    [Theory]
    [InlineData("public interface IShop { Task<Rep> GetAsync(Req request, CancellationToken ct); }", "RBWAM002")]
    [InlineData("public interface IShop { [AppMessage(\"shop.get\", 1)] Task<Rep> GetAsync(Req request); }", "RBWAM002")]
    [InlineData("public interface IShop { [AppMessage(\"shop.get\", 1)] Task GetAsync(Req request, CancellationToken ct); }", "RBWAM002")]
    [InlineData("public interface IShop { [AppMessage(\"shop.get\", 1)] Rep Get(Req request, CancellationToken ct); }", "RBWAM002")]
    [InlineData("public interface IShop { int Count { get; } }", "RBWAM002")]
    [InlineData("public interface IShop { [AppMessage(\"shop get\", 1)] Task<Rep> GetAsync(Req request, CancellationToken ct); }", "RBWAM003")]
    [InlineData("public interface IShop { [AppMessage(\"shop.get@2\", 1)] Task<Rep> GetAsync(Req request, CancellationToken ct); }", "RBWAM003")]
    [InlineData("public interface IShop { [AppMessage(\"shop.get\", 0)] Task<Rep> GetAsync(Req request, CancellationToken ct); }", "RBWAM003")]
    [InlineData("public interface IShop { [AppMessage(\"shop.get\", 1)] Task<Rep> AAsync(Req request, CancellationToken ct); [AppMessage(\"shop.get\", 1)] Task<Rep> BAsync(Req request, CancellationToken ct); }", "RBWAM004")]
    [InlineData("public interface IShop { [AppMessage(\"shop.get\", 1)] Task<string> GetAsync(Req request, CancellationToken ct); }", "RBWAM006")]
    public void Contract_mistakes_are_errors(string contract, string expected)
    {
        var (ids, generated, _) = Run("[AppMessageContract(typeof(Json))]\n" + contract);
        Assert.Contains(expected, ids);
        Assert.DoesNotContain(generated, g => g.EndsWith("Client.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void The_context_must_be_a_JsonSerializerContext()
    {
        var (ids, _, _) = Run("""
[AppMessageContract(typeof(Req))]
public interface IShop { [AppMessage("shop.get", 1)] Task<Rep> GetAsync(Req request, CancellationToken ct); }
""");
        Assert.Contains("RBWAM005", ids);
    }

    [Fact]
    public void A_generic_or_nested_contract_is_an_error()
    {
        Assert.Contains("RBWAM001", Run("""
[AppMessageContract(typeof(Json))]
public interface IShop<T> { [AppMessage("shop.get", 1)] Task<Rep> GetAsync(Req request, CancellationToken ct); }
""").Ids);
        Assert.Contains("RBWAM001", Run("""
public class Outer { [AppMessageContract(typeof(Json))] public interface IShop { [AppMessage("shop.get", 1)] Task<Rep> GetAsync(Req request, CancellationToken ct); } }
""").Ids);
    }
}
