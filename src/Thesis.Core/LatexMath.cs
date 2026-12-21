namespace Thesis.Core;

public abstract record MathNode;
public sealed record MathText(string Value) : MathNode;
public sealed record MathSequence(IReadOnlyList<MathNode> Children) : MathNode;
public sealed record MathFraction(MathNode Numerator, MathNode Denominator, bool NoBar = false) : MathNode;
public sealed record MathRadical(MathNode Value, MathNode? Degree = null) : MathNode;
public sealed record MathScript(MathNode Value, MathNode? Superscript, MathNode? Subscript) : MathNode;
public sealed record MathStyled(string Style, MathNode Content) : MathNode;
public sealed record MathDelimiter(string Open, string Close, MathNode Content) : MathNode;
public sealed record MathNary(string Operator, MathNode? Subscript, MathNode? Superscript, MathNode Body, bool LimitsUnderOver) : MathNode;
public sealed record MathAccent(string Accent, MathNode Content) : MathNode;
public sealed record MathBar(MathNode Content, bool Top) : MathNode;
public sealed record MathMatrix(IReadOnlyList<IReadOnlyList<MathNode>> Rows) : MathNode;
public sealed record MathEquationArray(IReadOnlyList<MathNode> Lines) : MathNode;

/// <summary>A bounded LaTeX math subset for academic theses. Unknown commands stay visible and the project keeps the original source.</summary>
public static class LatexMath
{
    private const int MaxSourceLength = 16000;
    private const int MaxNestingDepth = 64;
    private const int MaxMatrixRows = 64;
    private const int MaxMatrixColumns = 32;

    public static MathNode Parse(string source)
    {
        if (source.Length > MaxSourceLength) throw new InvalidDataException($"公式超过 {MaxSourceLength} 字符。");
        if (source.Any(character => char.IsControl(character) && character is not ('\t' or '\n' or '\r')))
            throw new InvalidDataException("公式包含 XML 不支持的控制字符。");
        var parser = new Parser(source);
        return parser.ReadSequence();
    }

    private sealed class Parser(string source)
    {
        private int position;
        private int depth;

        private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
        {
            // Greek lowercase
            ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ", ["epsilon"] = "ε", ["varepsilon"] = "ϵ",
            ["zeta"] = "ζ", ["eta"] = "η", ["theta"] = "θ", ["vartheta"] = "ϑ", ["iota"] = "ι", ["kappa"] = "κ",
            ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν", ["xi"] = "ξ", ["pi"] = "π", ["varpi"] = "ϖ", ["rho"] = "ρ", ["varrho"] = "ϱ",
            ["sigma"] = "σ", ["varsigma"] = "ς", ["tau"] = "τ", ["upsilon"] = "υ", ["phi"] = "φ", ["varphi"] = "ϕ", ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω",
            // Greek uppercase
            ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ", ["Xi"] = "Ξ", ["Pi"] = "Π", ["Sigma"] = "Σ", ["Upsilon"] = "Υ", ["Phi"] = "Φ", ["Psi"] = "Ψ", ["Omega"] = "Ω",
            // Large operators & calculus
            ["sum"] = "∑", ["prod"] = "∏", ["coprod"] = "∐", ["int"] = "∫", ["iint"] = "∬", ["iiint"] = "∭", ["oint"] = "∮",
            ["bigcup"] = "⋃", ["bigcap"] = "⋂", ["bigoplus"] = "⨁", ["bigotimes"] = "⨂",
            ["infty"] = "∞", ["partial"] = "∂", ["nabla"] = "∇", ["prime"] = "′", ["ell"] = "ℓ", ["hbar"] = "ℏ",
            ["Re"] = "ℜ", ["Im"] = "ℑ", ["aleph"] = "ℵ", ["degree"] = "°",
            // Binary & relational operators
            ["times"] = "×", ["cdot"] = "·", ["div"] = "÷", ["pm"] = "±", ["mp"] = "∓", ["circ"] = "∘", ["bullet"] = "•", ["star"] = "⋆",
            ["oplus"] = "⊕", ["ominus"] = "⊖", ["otimes"] = "⊗", ["odot"] = "⊙", ["setminus"] = "∖",
            ["le"] = "≤", ["leq"] = "≤", ["ge"] = "≥", ["geq"] = "≥", ["neq"] = "≠", ["ne"] = "≠",
            ["approx"] = "≈", ["equiv"] = "≡", ["sim"] = "∼", ["simeq"] = "≃", ["cong"] = "≅", ["propto"] = "∝",
            ["ll"] = "≪", ["gg"] = "≫", ["perp"] = "⊥", ["parallel"] = "∥", ["angle"] = "∠", ["triangle"] = "△",
            // Arrows & logic
            ["to"] = "→", ["rightarrow"] = "→", ["leftarrow"] = "←", ["leftrightarrow"] = "↔", ["mapsto"] = "↦",
            ["Rightarrow"] = "⇒", ["Leftarrow"] = "⇐", ["Leftrightarrow"] = "⇔", ["implies"] = "⇒", ["iff"] = "⇔",
            ["uparrow"] = "↑", ["downarrow"] = "↓", ["Uparrow"] = "⇑", ["Downarrow"] = "⇓",
            ["in"] = "∈", ["notin"] = "∉", ["ni"] = "∋", ["subset"] = "⊂", ["supset"] = "⊃", ["subseteq"] = "⊆", ["supseteq"] = "⊇",
            ["cup"] = "∪", ["cap"] = "∩", ["emptyset"] = "∅", ["varnothing"] = "∅",
            ["forall"] = "∀", ["exists"] = "∃", ["nexists"] = "∄", ["neg"] = "¬", ["lnot"] = "¬", ["land"] = "∧", ["lor"] = "∨",
            ["therefore"] = "∴", ["because"] = "∵",
            // Dots & delimiters
            ["ldots"] = "…", ["dots"] = "…", ["cdots"] = "⋯", ["vdots"] = "⋮", ["ddots"] = "⋱",
            ["vert"] = "|", ["Vert"] = "‖", ["langle"] = "⟨", ["rangle"] = "⟩", ["lfloor"] = "⌊", ["rfloor"] = "⌋", ["lceil"] = "⌈", ["rceil"] = "⌉",
            // Standard functions
            ["sin"] = "sin", ["cos"] = "cos", ["tan"] = "tan", ["cot"] = "cot", ["sec"] = "sec", ["csc"] = "csc",
            ["arcsin"] = "arcsin", ["arccos"] = "arccos", ["arctan"] = "arctan",
            ["sinh"] = "sinh", ["cosh"] = "cosh", ["tanh"] = "tanh",
            ["log"] = "log", ["ln"] = "ln", ["lg"] = "lg", ["exp"] = "exp",
            ["lim"] = "lim", ["limsup"] = "lim sup", ["liminf"] = "lim inf",
            ["max"] = "max", ["min"] = "min", ["sup"] = "sup", ["inf"] = "inf",
            ["arg"] = "arg", ["det"] = "det", ["dim"] = "dim", ["gcd"] = "gcd", ["ker"] = "ker", ["Pr"] = "Pr"
        };

        private static readonly Dictionary<string, (string Symbol, bool LimitsUnderOver)> NaryOperators = new(StringComparer.Ordinal)
        {
            ["sum"] = ("∑", true),
            ["prod"] = ("∏", true),
            ["coprod"] = ("∐", true),
            ["bigcup"] = ("⋃", true),
            ["bigcap"] = ("⋂", true),
            ["bigoplus"] = ("⨁", true),
            ["bigotimes"] = ("⨂", true),
            ["int"] = ("∫", false),
            ["iint"] = ("∬", false),
            ["iiint"] = ("∭", false),
            ["oint"] = ("∮", false)
        };

        private static readonly Dictionary<string, string> Accents = new(StringComparer.Ordinal)
        {
            ["hat"] = "\u0302",
            ["widehat"] = "\u0302",
            ["tilde"] = "\u0303",
            ["widetilde"] = "\u0303",
            ["bar"] = "\u0304",
            ["vec"] = "\u20D7",
            ["dot"] = "\u0307",
            ["ddot"] = "\u0308",
            ["acute"] = "\u0301",
            ["grave"] = "\u0300"
        };

        private static readonly Dictionary<string, (string? Open, string? Close)> MatrixEnvironments = new(StringComparer.Ordinal)
        {
            ["matrix"] = (null, null),
            ["pmatrix"] = ("(", ")"),
            ["bmatrix"] = ("[", "]"),
            ["Bmatrix"] = ("{", "}"),
            ["vmatrix"] = ("|", "|"),
            ["Vmatrix"] = ("‖", "‖"),
            ["cases"] = ("{", "")
        };

        private static readonly HashSet<string> EquationArrayEnvironments = new(StringComparer.Ordinal)
        {
            "aligned", "align", "align*", "gathered", "gather", "gather*"
        };

        private static readonly HashSet<string> UprightFunctions = new(StringComparer.Ordinal)
        {
            "sin", "cos", "tan", "cot", "sec", "csc", "arcsin", "arccos", "arctan",
            "sinh", "cosh", "tanh", "log", "ln", "lg", "exp", "lim", "limsup", "liminf",
            "max", "min", "sup", "inf", "arg", "det", "dim", "gcd", "ker", "Pr"
        };

        public MathNode ReadSequence(char? end = null, bool stopAtRight = false, bool stopAtCellOrRow = false, string? stopAtEndEnv = null)
        {
            EnterDepth();
            var nodes = new List<MathNode>();
            while (position < source.Length)
            {
                SkipWhitespace();
                if (position >= source.Length) break;

                if (end is not null && source[position] == end)
                {
                    position++;
                    depth--;
                    return Collapse(nodes);
                }

                if (source[position] == '}') throw Error("多余的右花括号");

                if (stopAtCellOrRow && (source[position] == '&' || PeekDoubleBackslash()))
                    break;

                if (stopAtRight && PeekCommand("right"))
                    break;

                if (stopAtEndEnv is not null && PeekCommand("end"))
                    break;

                if (!stopAtRight && PeekCommand("right"))
                    throw Error(@"多余的 \right");

                nodes.Add(ReadScriptedAtom());
            }

            if (end is not null) throw Error("缺少右括号");
            depth--;
            return Collapse(nodes);
        }

        private MathNode ReadScriptedAtom()
        {
            if (TryReadNary(out var nary)) return nary!;

            var node = ReadAtom();
            var (sup, sub) = ReadScripts();
            return sup is not null || sub is not null ? new MathScript(node, sup, sub) : node;
        }

        private bool TryReadNary(out MathNode? result)
        {
            result = null;
            var saved = position;
            if (position >= source.Length || source[position] != '\\') return false;
            var command = PeekCommandName(position + 1);
            if (command is null || !NaryOperators.TryGetValue(command, out var spec)) return false;

            var afterCommand = position + 1 + command.Length;
            var cursor = afterCommand;
            var limitsOverride = spec.LimitsUnderOver;
            // Allow optional \limits / \nolimits immediately following the operator.
            var nextCursor = SkipSpaces(cursor);
            if (nextCursor < source.Length && source[nextCursor] == '\\')
            {
                var mod = PeekCommandName(nextCursor + 1);
                if (mod == "limits") { limitsOverride = true; cursor = nextCursor + 1 + mod.Length; }
                else if (mod == "nolimits") { limitsOverride = false; cursor = nextCursor + 1 + mod.Length; }
            }

            var checkScript = SkipSpaces(cursor);
            if (checkScript >= source.Length || source[checkScript] is not ('^' or '_'))
            {
                return false;
            }

            position = cursor;
            var (sup, sub) = ReadScripts();
            // Capture the immediately following operand when present so Word/WPS attaches it inside m:nary/m:e.
            var body = CanStartNaryBody() ? ReadScriptedAtom() : new MathSequence([]);
            result = new MathNary(spec.Symbol, sub, sup, body, limitsOverride);
            return true;
        }

        private bool CanStartNaryBody()
        {
            SkipWhitespace();
            if (position >= source.Length) return false;
            var c = source[position];
            if (c is '}' or ']' or '&' or '+' or '-' or '=' or ',' or ';' or ')' or '<' or '>') return false;
            if (PeekDoubleBackslash() || PeekCommand("right") || PeekCommand("end")) return false;
            return true;
        }

        private (MathNode? Sup, MathNode? Sub) ReadScripts()
        {
            MathNode? sup = null, sub = null;
            while (position < source.Length)
            {
                SkipWhitespace();
                if (position >= source.Length || source[position] is not ('^' or '_')) break;
                var script = source[position++];
                var value = ReadArgument();
                if (script == '^')
                {
                    if (sup is not null) throw Error("重复上标");
                    sup = value;
                }
                else
                {
                    if (sub is not null) throw Error("重复下标");
                    sub = value;
                }
            }
            return (sup, sub);
        }

        private MathNode ReadArgument()
        {
            EnterDepth();
            SkipWhitespace();
            if (position >= source.Length) throw Error("缺少公式参数");
            var result = ReadAtom();
            depth--;
            return result;
        }

        private MathNode ReadAtom()
        {
            var c = source[position++];
            if (c == '{') return ReadSequence('}');
            if (c is '^' or '_') throw Error("上下标缺少主体");
            if (c != '\\')
            {
                var length = char.IsHighSurrogate(c) && position < source.Length && char.IsLowSurrogate(source[position]) ? 2 : 1;
                if (length == 2) position++;
                return new MathText(source.Substring(position - length, length));
            }
            if (position == source.Length) return new MathText("\\");
            if (!char.IsLetter(source[position]))
            {
                var escaped = source[position++];
                return new MathText(escaped switch
                {
                    ',' or ':' or ';' or ' ' => " ",
                    '!' => "",
                    '\\' => "\n",
                    _ => escaped.ToString()
                });
            }

            var start = position;
            while (position < source.Length && char.IsLetter(source[position])) position++;
            var command = source[start..position];

            return command switch
            {
                "frac" or "dfrac" or "tfrac" => new MathFraction(ReadArgument(), ReadArgument()),
                "binom" or "dbinom" or "tbinom" => new MathDelimiter("(", ")", new MathFraction(ReadArgument(), ReadArgument(), NoBar: true)),
                "sqrt" => ReadRadical(),
                "left" => ReadDelimitedGroup(),
                "begin" => ReadEnvironment(),
                "overline" => new MathBar(ReadArgument(), Top: true),
                "underline" => new MathBar(ReadArgument(), Top: false),
                "text" or "mathrm" or "operatorname" => ReadTextStyle("normal"),
                "mathbf" or "boldsymbol" or "bm" => new MathStyled("bold", ReadArgument()),
                "mathit" => new MathStyled("italic", ReadArgument()),
                "mathbb" => new MathStyled("double-struck", ReadArgument()),
                "mathcal" => new MathStyled("script", ReadArgument()),
                "displaystyle" or "textstyle" or "scriptstyle" or "limits" or "nolimits" or "big" or "Big" or "bigg" or "Bigg" or "bigl" or "bigr" => new MathText(""),
                "quad" => new MathText("　"),
                "qquad" => new MathText("　　"),
                _ when Accents.TryGetValue(command, out var accent) => new MathAccent(accent, ReadArgument()),
                _ when UprightFunctions.Contains(command) => new MathStyled("normal", new MathText(Symbols[command])),
                _ => new MathText(Symbols.TryGetValue(command, out var symbol) ? symbol : "\\" + command)
            };
        }

        private MathRadical ReadRadical()
        {
            SkipWhitespace();
            MathNode? degree = null;
            if (position < source.Length && source[position] == '[')
            {
                position++;
                degree = ReadSequence(']');
            }
            return new MathRadical(ReadArgument(), degree);
        }

        private MathDelimiter ReadDelimitedGroup()
        {
            EnterDepth();
            var open = ReadDelimiterToken();
            var inner = ReadSequence(stopAtRight: true);
            if (!ConsumeCommand("right")) throw Error(@"缺少匹配的 \right");
            var close = ReadDelimiterToken();
            depth--;
            return new MathDelimiter(open, close, inner);
        }

        private string ReadDelimiterToken()
        {
            SkipWhitespace();
            if (position >= source.Length) throw Error("缺少定界符");
            var c = source[position++];
            if (c == '.') return "";
            if (c != '\\') return c.ToString();
            if (position >= source.Length) throw Error("缺少定界符");
            if (!char.IsLetter(source[position]))
            {
                var escaped = source[position++];
                return escaped switch
                {
                    '{' => "{",
                    '}' => "}",
                    '|' => "‖",
                    _ => escaped.ToString()
                };
            }
            var start = position;
            while (position < source.Length && char.IsLetter(source[position])) position++;
            var cmd = source[start..position];
            return cmd switch
            {
                "lbrace" => "{",
                "rbrace" => "}",
                "vert" => "|",
                "Vert" => "‖",
                "langle" => "⟨",
                "rangle" => "⟩",
                "lfloor" => "⌊",
                "rfloor" => "⌋",
                "lceil" => "⌈",
                "rceil" => "⌉",
                _ => Symbols.TryGetValue(cmd, out var sym) ? sym : "\\" + cmd
            };
        }

        private MathNode ReadEnvironment()
        {
            EnterDepth();
            var name = ReadBracedLiteral("环境名");
            if (MatrixEnvironments.TryGetValue(name, out var delimiters))
            {
                var rows = ReadMatrixRows(name);
                depth--;
                MathNode matrix = new MathMatrix(rows);
                if (delimiters.Open is not null || delimiters.Close is not null)
                    matrix = new MathDelimiter(delimiters.Open ?? "", delimiters.Close ?? "", matrix);
                return matrix;
            }

            if (EquationArrayEnvironments.Contains(name))
            {
                var lines = ReadEquationLines(name);
                depth--;
                return new MathEquationArray(lines);
            }

            throw Error($"不支持的公式环境：{name}");
        }

        private List<IReadOnlyList<MathNode>> ReadMatrixRows(string envName)
        {
            var rows = new List<IReadOnlyList<MathNode>>();
            var currentRow = new List<MathNode>();

            while (position < source.Length)
            {
                SkipWhitespace();
                if (PeekCommand("end"))
                {
                    if (currentRow.Count > 0) rows.Add(currentRow);
                    break;
                }

                var cell = ReadSequence(stopAtCellOrRow: true, stopAtEndEnv: envName);
                currentRow.Add(cell);
                if (currentRow.Count > MaxMatrixColumns) throw Error($"矩阵列数超过 {MaxMatrixColumns} 列");

                SkipWhitespace();
                if (position < source.Length && source[position] == '&')
                {
                    position++;
                    continue;
                }

                if (ConsumeDoubleBackslash())
                {
                    rows.Add(currentRow);
                    if (rows.Count > MaxMatrixRows) throw Error($"矩阵行数超过 {MaxMatrixRows} 行");
                    currentRow = [];
                    continue;
                }

                if (PeekCommand("end"))
                {
                    rows.Add(currentRow);
                    break;
                }

                throw Error($"矩阵环境 {envName} 缺少 \\end{{{envName}}}");
            }

            ConsumeEndEnvironment(envName);
            if (rows.Count == 0) rows.Add([new MathSequence([])]);
            return rows;
        }

        private List<MathNode> ReadEquationLines(string envName)
        {
            var lines = new List<MathNode>();
            var lineParts = new List<MathNode>();

            while (position < source.Length)
            {
                SkipWhitespace();
                if (PeekCommand("end"))
                {
                    if (lineParts.Count > 0) lines.Add(Collapse(lineParts));
                    break;
                }

                var segment = ReadSequence(stopAtCellOrRow: true, stopAtEndEnv: envName);
                if (segment is not MathSequence { Children.Count: 0 }) lineParts.Add(segment);

                SkipWhitespace();
                if (position < source.Length && source[position] == '&')
                {
                    position++;
                    continue;
                }

                if (ConsumeDoubleBackslash())
                {
                    lines.Add(Collapse(lineParts));
                    if (lines.Count > MaxMatrixRows) throw Error($"方程组行数超过 {MaxMatrixRows} 行");
                    lineParts = [];
                    continue;
                }

                if (PeekCommand("end"))
                {
                    lines.Add(Collapse(lineParts));
                    break;
                }

                throw Error($"方程组环境 {envName} 缺少 \\end{{{envName}}}");
            }

            ConsumeEndEnvironment(envName);
            if (lines.Count == 0) lines.Add(new MathSequence([]));
            return lines;
        }

        private void ConsumeEndEnvironment(string expectedName)
        {
            if (!ConsumeCommand("end")) throw Error($"缺少 \\end{{{expectedName}}}");
            var actual = ReadBracedLiteral("环境名");
            if (!string.Equals(actual, expectedName, StringComparison.Ordinal))
                throw Error($"环境不匹配：期望 \\end{{{expectedName}}}，实际为 \\end{{{actual}}}");
        }

        private MathStyled ReadTextStyle(string style)
        {
            SkipWhitespace();
            if (position < source.Length && source[position] == '{')
            {
                var begin = ++position;
                var nesting = 1;
                while (position < source.Length && nesting > 0)
                {
                    var next = source[position++];
                    if (next == '{') nesting++;
                    else if (next == '}') nesting--;
                }
                if (nesting > 0) throw Error("文本缺少右花括号");
                return new MathStyled(style, new MathText(source[begin..(position - 1)]));
            }
            return new MathStyled(style, ReadArgument());
        }

        private string ReadBracedLiteral(string label)
        {
            SkipWhitespace();
            if (position >= source.Length || source[position] != '{') throw Error($"{label}缺少左花括号");
            var begin = ++position;
            while (position < source.Length && source[position] != '}') position++;
            if (position >= source.Length) throw Error($"{label}缺少右花括号");
            var text = source[begin..position].Trim();
            position++;
            return text;
        }

        private bool PeekCommand(string name)
        {
            if (position >= source.Length || source[position] != '\\') return false;
            return string.Equals(PeekCommandName(position + 1), name, StringComparison.Ordinal);
        }

        private bool ConsumeCommand(string name)
        {
            SkipWhitespace();
            if (!PeekCommand(name)) return false;
            position += 1 + name.Length;
            return true;
        }

        private string? PeekCommandName(int start)
        {
            if (start >= source.Length || !char.IsLetter(source[start])) return null;
            var end = start;
            while (end < source.Length && char.IsLetter(source[end])) end++;
            return source[start..end];
        }

        private bool PeekDoubleBackslash() => position + 1 < source.Length && source[position] == '\\' && source[position + 1] == '\\';

        private bool ConsumeDoubleBackslash()
        {
            if (!PeekDoubleBackslash()) return false;
            position += 2;
            // Optional row spacing syntax \\[4pt]
            SkipWhitespace();
            if (position < source.Length && source[position] == '[')
            {
                while (position < source.Length && source[position] != ']') position++;
                if (position < source.Length) position++;
            }
            return true;
        }

        private void SkipWhitespace()
        {
            while (position < source.Length && char.IsWhiteSpace(source[position])) position++;
        }

        private int SkipSpaces(int index)
        {
            while (index < source.Length && char.IsWhiteSpace(source[index])) index++;
            return index;
        }

        private void EnterDepth()
        {
            if (++depth > MaxNestingDepth) throw new InvalidDataException($"公式嵌套超过 {MaxNestingDepth} 层。");
        }

        private static MathNode Collapse(List<MathNode> nodes) => nodes.Count == 1 ? nodes[0] : new MathSequence(nodes);

        private InvalidDataException Error(string message) => new($"{message}（位置 {position}）。");
    }
}
