; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
RBWAM001 | AppMessages | Error | Contract must be a non-generic top-level interface
RBWAM002 | AppMessages | Error | Member can't be in an app message contract
RBWAM003 | AppMessages | Error | App message name or version is not valid
RBWAM004 | AppMessages | Error | Two methods use the same app message name and version
RBWAM005 | AppMessages | Error | The JSON context must be a JsonSerializerContext
RBWAM006 | AppMessages | Error | A request or reply type is missing from the JSON context
