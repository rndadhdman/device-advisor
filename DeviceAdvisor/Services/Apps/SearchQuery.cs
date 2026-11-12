using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DeviceAdvisor.Services.Apps;

/// <summary>What a single entry offers a query while it is being matched. A ref struct, so nothing is allocated.</summary>
public readonly ref struct MatchContext
{
    public MatchContext(ReadOnlySpan<char> name, ReadOnlySpan<char> path, long size, long modifiedTicks, bool isFolder)
    {
        Name = name;
        Path = path;
        Size = size;
        ModifiedTicks = modifiedTicks;
        IsFolder = isFolder;
    }

    public ReadOnlySpan<char> Name { get; }

    /// <summary>The full path, or empty when the query never asked for one.</summary>
    public ReadOnlySpan<char> Path { get; }

    public long Size { get; }
    public long ModifiedTicks { get; }
    public bool IsFolder { get; }
}

/// <summary>
/// The Quick Search query language. It is ours, not anyone else's: plain substrings, <c>*</c> and <c>?</c>
/// wildcards, quoted phrases, <c>!</c> for not, <c>|</c> for or, a space for and, and the filters
/// <c>ext:</c>, <c>path:</c>, <c>folder:</c>, <c>file:</c>, <c>size:</c>, <c>dm:</c> and <c>regex:</c>.
/// A term is compiled once and then matched allocation-free against the name pool.
/// </summary>
public sealed class SearchQuery
{
    public const string SyntaxHelp = """
        pictures            every name containing "pictures"
        holiday photos      both words, in any order (a space means and)
        "annual report"     the quoted phrase exactly
        *.mp3               a wildcard over the whole name (* and ? both work)
        ext:mp3;flac;wav    one of these extensions
        !draft              names that do not contain "draft"
        invoice|receipt     either word
        path:\Projects\     the full path contains this
        folder:             folders only — folder:src for folders named like "src"
        file:               files only
        size:>10mb          larger than 10 MB (also <, >=, <=, = and 1mb..5mb)
        dm:today            changed today (yesterday, thisweek, lastweek, thismonth,
                            lastmonth, thisyear, lastyear, 2026-09-01, 2026-09-01..2026-09-14,
                            >2026-09-01, <2026-09-01)
        regex:^IMG_\d+      a .NET regular expression over the name
        """;

    private readonly Node? _root;

    private SearchQuery(Node? root, string text)
    {
        _root = root;
        Text = text;
    }

    public string Text { get; }
    public string? Error { get; private init; }
    public bool IsEmpty => _root is null;

    /// <summary>True when at least one term looks at the full path, so the scan has to build one.</summary>
    public bool NeedsPath { get; private init; }

    public bool IncludeHidden { get; set; } = true;

    private IReadOnlyList<RegexNode> Regexes { get; init; } = Array.Empty<RegexNode>();

    /// <summary>
    /// A regular expression can be written so that matching one name takes seconds. Each one is capped per name
    /// and the whole query gets a total budget; once that is spent the expression stops being evaluated and the
    /// search says so, rather than pinning a core and ignoring the next keystroke.
    /// </summary>
    public bool RegexGaveUp => Regexes.Any(r => r.GaveUp);

    public string? RegexProblem => Regexes.FirstOrDefault(r => r.GaveUp)?.Problem;

    /// <summary>Starts a fresh time budget. Called once per search, before the scan.</summary>
    public void BeginSearch()
    {
        foreach (var r in Regexes) r.ResetBudget();
    }

    /// <summary>A plain-words description of the compiled query, for the blade and the self-test.</summary>
    public string Describe() => _root is null ? "everything" : _root.Describe();

    /// <summary>"10mb", "1.5 gb", "4096" → bytes. Shared with the duplicate finder's size limits.</summary>
    public static long ParseSizeText(string text) => SizeNode.ParseBytes(text);

    public bool Matches(ReadOnlySpan<char> name, ReadOnlySpan<char> path, long size, long modifiedTicks, bool isFolder)
    {
        if (_root is null) return true;
        var context = new MatchContext(name, path, size, modifiedTicks, isFolder);
        return _root.Eval(context);
    }

    // ==================================================================== parsing
    public static SearchQuery Parse(string? text)
    {
        text ??= "";
        var tokens = Tokenise(text);
        if (tokens.Count == 0) return new SearchQuery(null, text);
        try
        {
            var state = new ParseState();
            var index = 0;
            var root = ParseOr(tokens, ref index, state);
            return new SearchQuery(root, text)
            {
                NeedsPath = state.NeedsPath,
                Regexes = state.Regexes
            };
        }
        catch (Exception ex)
        {
            return new SearchQuery(null, text) { Error = ex.Message };
        }
    }

    private sealed class ParseState
    {
        public bool NeedsPath;
        public readonly List<RegexNode> Regexes = new();
    }

    private readonly record struct Token(string Value, bool Quoted, bool IsOr);

    private static List<Token> Tokenise(string text)
    {
        var tokens = new List<Token>();
        var builder = new StringBuilder();
        var quoted = false;
        var sawQuote = false;

        void Flush()
        {
            if (builder.Length == 0 && !sawQuote) return;
            tokens.Add(new Token(builder.ToString(), sawQuote, false));
            builder.Clear();
            sawQuote = false;
        }

        foreach (var c in text)
        {
            if (c == '"')
            {
                quoted = !quoted;
                sawQuote = true;
                continue;
            }
            if (!quoted && char.IsWhiteSpace(c))
            {
                Flush();
                continue;
            }
            if (!quoted && c == '|')
            {
                Flush();
                tokens.Add(new Token("|", false, true));
                continue;
            }
            builder.Append(c);
        }
        Flush();
        return tokens.Where(t => t.IsOr || t.Value.Length > 0 || t.Quoted).ToList();
    }

    private static Node ParseOr(List<Token> tokens, ref int index, ParseState state)
    {
        var branches = new List<Node> { ParseAnd(tokens, ref index, state) };
        while (index < tokens.Count && tokens[index].IsOr)
        {
            index++;
            if (index >= tokens.Count) break;
            branches.Add(ParseAnd(tokens, ref index, state));
        }
        return branches.Count == 1 ? branches[0] : new OrNode(branches);
    }

    private static Node ParseAnd(List<Token> tokens, ref int index, ParseState state)
    {
        var parts = new List<Node>();
        while (index < tokens.Count && !tokens[index].IsOr)
        {
            var node = ParseFactor(tokens[index], state);
            index++;
            if (node is not null) parts.Add(node);
        }
        if (parts.Count == 0) return new TrueNode();
        return parts.Count == 1 ? parts[0] : new AndNode(parts);
    }

    private static Node? ParseFactor(Token token, ParseState state)
    {
        var value = token.Value;
        var negate = false;
        if (!token.Quoted && value.StartsWith('!') && value.Length > 1)
        {
            negate = true;
            value = value[1..];
        }
        var node = ParseTerm(value, token.Quoted, state);
        if (node is null) return null;
        return negate ? new NotNode(node) : node;
    }

    private static Node? ParseTerm(string value, bool quoted, ParseState state)
    {
        if (value.Length == 0) return null;
        if (!quoted)
        {
            var colon = value.IndexOf(':');
            if (colon > 0)
            {
                var keyword = value[..colon].ToLowerInvariant();
                var argument = value[(colon + 1)..];
                switch (keyword)
                {
                    case "ext":
                        return new ExtensionNode(argument.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(e => e.TrimStart('.').ToLowerInvariant()).ToArray());
                    case "path":
                        state.NeedsPath = true;
                        return new PathNode(argument);
                    case "folder":
                    case "dir":
                        // No query-wide flag: `!folder:x` and `a|file:b` have to keep seeing the other kind, so
                        // the test belongs in the branch that asked for it and nowhere else.
                        return argument.Length == 0 ? new KindNode(true) : new AndNode(new List<Node> { new KindNode(true), TextTerm(argument) });
                    case "file":
                        return argument.Length == 0 ? new KindNode(false) : new AndNode(new List<Node> { new KindNode(false), TextTerm(argument) });
                    case "size":
                        return SizeNode.Parse(argument);
                    case "dm":
                    case "modified":
                        return DateNode.Parse(argument);
                    case "regex":
                        var node = new RegexNode(argument);
                        state.Regexes.Add(node);
                        return node;
                }
            }
            if (value.Contains('\\') || value.Contains('/'))
            {
                // Anything with a separator in it is clearly about the path, not the name.
                state.NeedsPath = true;
                return new PathNode(value.Replace('/', '\\'));
            }
            if (value.Contains('*') || value.Contains('?')) return new WildcardNode(value);
        }
        return TextTerm(value);
    }

    private static Node TextTerm(string value) =>
        value.Contains('*') || value.Contains('?') ? new WildcardNode(value) : new SubstringNode(value);

    // ==================================================================== nodes
    private abstract class Node
    {
        public abstract bool Eval(in MatchContext c);
        public abstract string Describe();
    }

    private sealed class TrueNode : Node
    {
        public override bool Eval(in MatchContext c) => true;
        public override string Describe() => "everything";
    }

    private sealed class AndNode : Node
    {
        private readonly List<Node> _parts;
        public AndNode(List<Node> parts) => _parts = parts;

        public override bool Eval(in MatchContext c)
        {
            foreach (var p in _parts)
                if (!p.Eval(c))
                    return false;
            return true;
        }

        public override string Describe() => string.Join(" and ", _parts.Select(p => p.Describe()));
    }

    private sealed class OrNode : Node
    {
        private readonly List<Node> _parts;
        public OrNode(List<Node> parts) => _parts = parts;

        public override bool Eval(in MatchContext c)
        {
            foreach (var p in _parts)
                if (p.Eval(c))
                    return true;
            return false;
        }

        public override string Describe() => "(" + string.Join(" or ", _parts.Select(p => p.Describe())) + ")";
    }

    private sealed class NotNode : Node
    {
        private readonly Node _inner;
        public NotNode(Node inner) => _inner = inner;
        public override bool Eval(in MatchContext c) => !_inner.Eval(c);
        public override string Describe() => "not " + _inner.Describe();
    }

    private sealed class SubstringNode : Node
    {
        private readonly string _value;
        public SubstringNode(string value) => _value = value;

        public override bool Eval(in MatchContext c) => c.Name.Contains(_value, StringComparison.OrdinalIgnoreCase);

        public override string Describe() => "name contains \"" + _value + "\"";
    }

    private sealed class PathNode : Node
    {
        private readonly string _value;
        public PathNode(string value) => _value = value;

        public override bool Eval(in MatchContext c) =>
            c.Path.Length > 0 && c.Path.Contains(_value, StringComparison.OrdinalIgnoreCase);

        public override string Describe() => "path contains \"" + _value + "\"";
    }

    private sealed class WildcardNode : Node
    {
        private readonly string _pattern;
        public WildcardNode(string pattern) => _pattern = pattern;

        public override bool Eval(in MatchContext c) => Glob(c.Name, _pattern);

        public override string Describe() => "name matches " + _pattern;
    }

    private sealed class RegexNode : Node
    {
        /// <summary>Per-name cap. Long enough for any sane pattern, short enough that a bad one cannot stall a scan.</summary>
        private static readonly TimeSpan PerName = TimeSpan.FromMilliseconds(20);

        /// <summary>Total the expression may spend across one whole search before it is abandoned.</summary>
        private static readonly TimeSpan PerSearch = TimeSpan.FromMilliseconds(750);

        private readonly Regex _regex;
        private long _spentTicks;
        private int _timeouts;

        public RegexNode(string pattern)
        {
            _regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PerName);
        }

        public bool GaveUp { get; private set; }

        public string? Problem => GaveUp
            ? "The expression " + _regex + " is taking too long on this many names, so it was abandoned part-way. Anchor it (^…) or make it more specific."
            : null;

        public void ResetBudget()
        {
            _spentTicks = 0;
            _timeouts = 0;
            GaveUp = false;
        }

        public override bool Eval(in MatchContext c)
        {
            if (GaveUp) return false;
            var start = Stopwatch.GetTimestamp();
            try
            {
                return _regex.IsMatch(c.Name);
            }
            catch (RegexMatchTimeoutException)
            {
                if (++_timeouts >= 8) GaveUp = true;
                return false;
            }
            finally
            {
                _spentTicks += Stopwatch.GetTimestamp() - start;
                if (!GaveUp && _spentTicks > PerSearch.Ticks * (Stopwatch.Frequency / (double)TimeSpan.TicksPerSecond)) GaveUp = true;
            }
        }

        public override string Describe() => "name matches the expression " + _regex;
    }

    private sealed class ExtensionNode : Node
    {
        private readonly string[] _extensions;
        public ExtensionNode(string[] extensions) => _extensions = extensions;

        public override bool Eval(in MatchContext c)
        {
            if (c.IsFolder) return false;
            var dot = c.Name.LastIndexOf('.');
            if (dot < 0 || dot == c.Name.Length - 1) return false;
            var ext = c.Name[(dot + 1)..];
            foreach (var e in _extensions)
                if (ext.Equals(e, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        public override string Describe() => "extension is one of " + string.Join(", ", _extensions);
    }

    private sealed class KindNode : Node
    {
        private readonly bool _folders;
        public KindNode(bool folders) => _folders = folders;
        public override bool Eval(in MatchContext c) => c.IsFolder == _folders;
        public override string Describe() => _folders ? "is a folder" : "is a file";
    }

    private sealed class SizeNode : Node
    {
        private readonly long _min;
        private readonly long _max;
        private readonly string _text;

        private SizeNode(long min, long max, string text)
        {
            _min = min;
            _max = max;
            _text = text;
        }

        public override bool Eval(in MatchContext c)
        {
            if (c.IsFolder) return false;
            // A size we have not read yet cannot be judged, so it does not match a size filter.
            if (c.Size < 0) return false;
            return c.Size >= _min && c.Size <= _max;
        }

        public override string Describe() => "size " + _text;

        public static Node Parse(string argument)
        {
            var text = argument.Trim();
            if (text.Length == 0) throw new FormatException("size: needs a value, for example size:>10mb");

            var range = text.Split("..", StringSplitOptions.RemoveEmptyEntries);
            if (text.Contains("..") && range.Length == 2)
                return new SizeNode(ParseBytes(range[0]), ParseBytes(range[1]), text);

            if (text.StartsWith(">=")) return new SizeNode(ParseBytes(text[2..]), long.MaxValue, text);
            if (text.StartsWith("<=")) return new SizeNode(0, ParseBytes(text[2..]), text);
            if (text.StartsWith('>')) return new SizeNode(ParseBytes(text[1..]) + 1, long.MaxValue, text);
            if (text.StartsWith('<')) return new SizeNode(0, Math.Max(0, ParseBytes(text[1..]) - 1), text);
            if (text.StartsWith('=')) text = text[1..];
            var exact = ParseBytes(text);
            return new SizeNode(exact, exact, argument);
        }

        public static long ParseBytes(string text)
        {
            text = text.Trim().ToLowerInvariant();
            if (text.Length == 0) throw new FormatException("a size was expected");
            var multiplier = 1L;
            foreach (var (suffix, factor) in new (string, long)[]
                     {
                         ("tb", 1L << 40), ("gb", 1L << 30), ("mb", 1L << 20), ("kb", 1L << 10),
                         ("t", 1L << 40), ("g", 1L << 30), ("m", 1L << 20), ("k", 1L << 10), ("b", 1)
                     })
            {
                if (!text.EndsWith(suffix)) continue;
                multiplier = factor;
                text = text[..^suffix.Length].Trim();
                break;
            }
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new FormatException("\"" + text + "\" is not a size");
            return (long)(value * multiplier);
        }
    }

    private sealed class DateNode : Node
    {
        private readonly long _from;
        private readonly long _to;
        private readonly string _text;

        private DateNode(DateTime from, DateTime to, string text)
        {
            _from = from.ToUniversalTime().Ticks;
            _to = to.ToUniversalTime().Ticks;
            _text = text;
        }

        public override bool Eval(in MatchContext c) =>
            c.ModifiedTicks > 0 && c.ModifiedTicks >= _from && c.ModifiedTicks <= _to;

        public override string Describe() => "modified " + _text;

        public static Node Parse(string argument)
        {
            var text = argument.Trim().ToLowerInvariant();
            if (text.Length == 0) throw new FormatException("dm: needs a value, for example dm:today");
            var today = DateTime.Today;
            switch (text)
            {
                case "today": return new DateNode(today, today.AddDays(1).AddTicks(-1), text);
                case "yesterday": return new DateNode(today.AddDays(-1), today.AddTicks(-1), text);
                case "thisweek": return new DateNode(StartOfWeek(today), today.AddDays(1).AddTicks(-1), text);
                case "lastweek": return new DateNode(StartOfWeek(today).AddDays(-7), StartOfWeek(today).AddTicks(-1), text);
                case "thismonth": return new DateNode(new DateTime(today.Year, today.Month, 1), today.AddDays(1).AddTicks(-1), text);
                case "lastmonth":
                    var firstOfThis = new DateTime(today.Year, today.Month, 1);
                    return new DateNode(firstOfThis.AddMonths(-1), firstOfThis.AddTicks(-1), text);
                case "thisyear": return new DateNode(new DateTime(today.Year, 1, 1), today.AddDays(1).AddTicks(-1), text);
                case "lastyear": return new DateNode(new DateTime(today.Year - 1, 1, 1), new DateTime(today.Year, 1, 1).AddTicks(-1), text);
            }

            if (text.Contains(".."))
            {
                var parts = text.Split("..", StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2) throw new FormatException("a date range looks like dm:2026-09-01..2026-09-14");
                return new DateNode(Day(parts[0]), Day(parts[1]).AddDays(1).AddTicks(-1), text);
            }
            if (text.StartsWith(">=")) return new DateNode(Day(text[2..]), DateTime.MaxValue, text);
            if (text.StartsWith("<=")) return new DateNode(DateTime.MinValue.AddYears(1), Day(text[2..]).AddDays(1).AddTicks(-1), text);
            if (text.StartsWith('>')) return new DateNode(Day(text[1..]).AddDays(1), DateTime.MaxValue, text);
            if (text.StartsWith('<')) return new DateNode(DateTime.MinValue.AddYears(1), Day(text[1..]).AddTicks(-1), text);
            var day = Day(text);
            return new DateNode(day, day.AddDays(1).AddTicks(-1), text);
        }

        private static DateTime StartOfWeek(DateTime day) => day.AddDays(-(int)day.DayOfWeek);

        private static DateTime Day(string text)
        {
            if (DateTime.TryParseExact(text.Trim(), new[] { "yyyy-MM-dd", "yyyy/MM/dd", "yyyyMMdd" },
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)) return value;
            if (DateTime.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out value)) return value.Date;
            throw new FormatException("\"" + text + "\" is not a date (use 2026-09-01)");
        }
    }

    // ==================================================================== wildcard matching
    /// <summary>
    /// Anchored <c>*</c> / <c>?</c> matching over a span, iterative so a pathological pattern cannot blow the
    /// stack and nothing is allocated per candidate.
    /// </summary>
    public static bool Glob(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        int t = 0, p = 0, starP = -1, starT = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || Same(pattern[p], text[t])))
            {
                t++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starP = p++;
                starT = t;
            }
            else if (starP >= 0)
            {
                p = starP + 1;
                t = ++starT;
            }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private static bool Same(char a, char b) => a == b || char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
}
