using System.Text;

namespace AgentHost.Tui;

/// <summary>
/// 代码块轻量语法高亮（2026-12-10）。
///
/// <para><b>为什么自己写</b>：Spectre 没有内置代码高亮；引入完整 highlighter
/// （如 ColorCode / Prism）会把一大堆语言定义拖进宿主，而 TUI 里绝大多数代码块
/// 只需要"关键字、字符串、注释、数字"四种颜色就能读。这里的取舍是：
/// 覆盖常见语言的关键字表 + 一个线性扫描器，不追求语法精确。</para>
///
/// <para><b>为什么用分段而不是正则替换</b>：Spectre 的 markup 用方括号，正文里的
/// <c>[</c> 必须转义成 <c>[[</c>。如果先转义再往字符串里塞 <c>[teal]</c>，
/// 标记本身很容易被二次转义或和转义序列搅在一起（Inline() 踩过这个坑）。
/// 这里先把原文切成 (类别, 原文) 片段，每段**单独**转义后再包颜色。</para>
///
/// <para><b>为什么不做多行状态</b>：C# 的 verbatim string、JS 的模板字符串跨行，
/// 完整处理要维护块状态。TUI 是逐行渲染的，跨行状态会和流式缓冲耦合；
/// 这里只在单行内识别，代价是跨行字符串的第二行不会被着色（不影响可读性）。</para>
/// </summary>
internal static class TuiSyntaxHighlight
{
    private enum Kind { Plain, Comment, String, Keyword, Number, Function }

    /// <summary>常见语言的关键字。按语言分组，未列出的语言用 Common 保底。</summary>
    private static readonly Dictionary<string, HashSet<string>> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["common"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "true", "false", "null", "nil", "none", "undefined", "this", "self",
            "return", "if", "else", "for", "while", "break", "continue", "throw", "try", "catch", "finally",
        },
        ["csharp"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "using", "namespace", "class", "struct", "interface", "enum", "record", "public", "private",
            "protected", "internal", "static", "readonly", "sealed", "abstract", "virtual", "override",
            "void", "var", "new", "async", "await", "task", "string", "int", "long", "bool", "double",
            "decimal", "object", "dynamic", "is", "as", "in", "out", "ref", "params", "switch", "case",
            "default", "foreach", "do", "base", "get", "set", "init", "where", "typeof", "nameof",
        },
        ["js"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "const", "let", "var", "function", "arrow", "class", "extends", "import", "from", "export",
            "default", "async", "await", "new", "typeof", "instanceof", "switch", "case", "break",
            "try", "catch", "finally", "yield", "delete", "void", "interface", "type", "enum",
        },
        ["python"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "def", "class", "import", "from", "as", "pass", "with", "lambda", "yield", "global",
            "nonlocal", "raise", "except", "finally", "elif", "not", "and", "or", "is", "in",
            "int", "str", "float", "bool", "list", "dict", "set", "tuple", "self",
        },
        ["sql"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "select", "from", "where", "join", "left", "right", "inner", "outer", "on", "group", "by",
            "order", "having", "limit", "offset", "insert", "into", "values", "update", "set", "delete",
            "create", "table", "index", "alter", "drop", "and", "or", "not", "null", "as", "distinct",
            "count", "sum", "avg", "min", "max", "case", "when", "then", "else", "end",
        },
        ["shell"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "echo", "cd", "set", "export", "if", "then", "else", "fi", "for", "do", "done", "while",
            "case", "esac", "function", "local", "return", "exit", "source", "sudo", "grep", "sed",
            "awk", "cat", "cp", "mv", "rm", "mkdir", "touch", "chmod", "chown", "curl", "pip", "npm",
        },
    };

    private static readonly Dictionary<string, string> LanguageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["c#"] = "csharp", ["cs"] = "csharp", ["dotnet"] = "csharp",
        ["javascript"] = "js", ["jsx"] = "js", ["ts"] = "js", ["typescript"] = "js", ["tsx"] = "js",
        ["py"] = "python",
        ["sh"] = "shell", ["bash"] = "shell", ["zsh"] = "shell", ["powershell"] = "shell", ["ps1"] = "shell",
        ["cmd"] = "shell",
    };

    /// <summary>JSON/YAML 也用 common 的关键字（true/false/null），但引号里的 key 后面跟冒号时单独着色。</summary>
    private static bool IsDataLanguage(string lang) =>
        lang is "json" or "jsonc" or "yaml" or "yml" or "toml";

    /// <summary>
    /// 把一行代码转成 Spectre markup。返回值可以直接喂给 <c>AnsiConsole.MarkupLine</c>。
    /// </summary>
    public static string Format(string raw, string language)
    {
        if (string.IsNullOrEmpty(raw)) return "";

        var lang = language.Trim().ToLowerInvariant();
        lang = LanguageAliases.GetValueOrDefault(lang, lang);
        var keywords = Keywords.GetValueOrDefault(lang, Keywords["common"]);
        var dataLang = IsDataLanguage(lang);

        var sb = new StringBuilder();
        var plain = new StringBuilder();
        var i = 0;

        void FlushPlain()
        {
            if (plain.Length == 0) return;
            sb.Append(Escape(plain.ToString()));
            plain.Clear();
        }

        void Emit(Kind kind, string text)
        {
            FlushPlain();
            if (text.Length == 0) return;
            var color = kind switch
            {
                Kind.Comment => "grey",
                Kind.String => "lime",
                Kind.Keyword => "magenta",
                Kind.Number => "yellow",
                Kind.Function => "aqua",
                _ => null,
            };
            if (color is null) sb.Append(Escape(text));
            else sb.Append('[').Append(color).Append(']').Append(Escape(text)).Append("[/]");
        }

        // 注释前缀按语言挑：SQL 用 --，Python/shell/yaml 用 #，其余用 //
        var hashComments = lang is "python" or "shell" or "yaml" or "yml" or "toml";
        var dashComments = lang == "sql";

        while (i < raw.Length)
        {
            var c = raw[i];

            // 行注释（只在本行内生效，闭环字符串里的 // 会先被字符串分支吃掉）
            var isSlashComment = c == '/' && i + 1 < raw.Length && raw[i + 1] == '/';
            var isHashComment = hashComments && c == '#';
            var isDashComment = dashComments && c == '-' && i + 1 < raw.Length && raw[i + 1] == '-';
            if (isSlashComment || isHashComment || isDashComment)
            {
                Emit(Kind.Comment, raw[i..]);
                break;
            }

            // 字符串：处理 \" 这类转义，避免提前闭合
            if (c is '"' or '\'' or '`')
            {
                var start = i++;
                while (i < raw.Length)
                {
                    if (raw[i] == '\\' && i + 1 < raw.Length) { i += 2; continue; }
                    if (raw[i] == c) { i++; break; }
                    i++;
                }
                var text = raw[start..i];

                // JSON/YAML 的 key：字符串后面紧跟冒号
                var after = i;
                while (after < raw.Length && (raw[after] == ' ' || raw[after] == '\t')) after++;
                Emit(dataLang && after < raw.Length && raw[after] == ':' ? Kind.Function : Kind.String, text);
                continue;
            }

            // 数字（含 0x / 小数 / 负号前的数字；负号留给 Plain，视觉上没差别）
            if (char.IsDigit(c))
            {
                var start = i;
                while (i < raw.Length && (char.IsDigit(raw[i]) || raw[i] == '.' || raw[i] == '_'
                                          || (raw[i] >= 'a' && raw[i] <= 'f') || (raw[i] >= 'A' && raw[i] <= 'F'))) i++;
                Emit(Kind.Number, raw[start..i]);
                continue;
            }

            // 标识符 / 关键字 / 函数调用名
            if (char.IsLetter(c) || c == '_' || c == '@')
            {
                var start = i;
                while (i < raw.Length && (char.IsLetterOrDigit(raw[i]) || raw[i] == '_')) i++;
                var word = raw[start..i];

                // 通用关键字（return / true / null …）对所有语言生效，不能只查语言专属表
                if (keywords.Contains(word) || Keywords["common"].Contains(word)) Emit(Kind.Keyword, word);
                else
                {
                    var after = i;
                    while (after < raw.Length && (raw[after] == ' ' || raw[after] == '\t')) after++;
                    if (after < raw.Length && raw[after] == '(') Emit(Kind.Function, word);
                    else plain.Append(word);
                }
                continue;
            }

            plain.Append(c);
            i++;
        }

        FlushPlain();
        return sb.ToString();
    }

    /// <summary>Spectre 的 markup 用方括号，正文里的 <c>[</c> 必须成对转义。</summary>
    private static string Escape(string text) => text.Replace("[", "[[").Replace("]", "]]");
}
