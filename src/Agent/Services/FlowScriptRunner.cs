using Core.Interfaces;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using System.Text.RegularExpressions;

namespace Agent.Services;

/// <summary>流程 Script 节点：用 Roslyn 执行 C# 脚本，可读写 Vars 字典。</summary>
public sealed class FlowScriptRunner : IFlowScriptRunner
{
    private static readonly ScriptOptions Options = ScriptOptions.Default
        .WithReferences(
            typeof(object).Assembly,
            typeof(Enumerable).Assembly,
            typeof(Dictionary<,>).Assembly,
            typeof(Regex).Assembly,
            typeof(HttpClient).Assembly,
            typeof(System.Text.Json.JsonSerializer).Assembly,
            typeof(System.Data.DataTable).Assembly,
            typeof(Newtonsoft.Json.JsonConvert).Assembly)
        .WithImports(
            "System",
            "System.Linq",
            "System.Collections.Generic",
            "System.Text",
            "System.Text.Json",
            "System.Text.RegularExpressions",
            "System.Net.Http",
            "Newtonsoft.Json",
            "Newtonsoft.Json.Linq");

    public async Task<string> ExecuteAsync(
        string code,
        IDictionary<string, object> variables,
        CancellationToken ct)
    {
        var globals = new FlowScriptGlobals(variables);
        var state = await CSharpScript.RunAsync(
            code,
            Options,
            globals,
            cancellationToken: ct);

        return state.ReturnValue?.ToString()
               ?? globals.Result?.ToString()
               ?? "";
    }
}

public sealed class FlowScriptGlobals
{
    public FlowScriptGlobals(IDictionary<string, object> vars) => Vars = vars;

    public IDictionary<string, object> Vars { get; }

    public object? Result { get; set; }

    public object? Get(string name)
        => Vars.TryGetValue(name, out var value) ? value : null;

    public string Str(string name)
        => Vars.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    public void Set(string name, object? value)
        => Vars[name] = value ?? "";
}
