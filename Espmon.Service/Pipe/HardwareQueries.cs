using HWKit;

using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace Espmon.Service;

/// <summary>
/// The query editor's view of HWKit: parse, preview, path completion and the
/// suggestion menu. This is what QuerySelector used to do in-process, so the
/// application no longer needs HWKit at all.
/// </summary>
[SupportedOSPlatform("windows")]
sealed class HardwareQueries
{
    const int MaxResults = 50;
    const int MaxCachedExpressions = 64;

    readonly PortController _port;

    // Parsed expressions are cached per client by their text, so polling the
    // same text keeps the same expression object and history functions such
    // as past(...) accumulate samples the way they did in the old app.
    readonly Dictionary<ClientConnection, Dictionary<string, HardwareInfoExpression>> _cache = [];

    public HardwareQueries(PortController port)
    {
        _port = port;
    }

    public void Forget(ClientConnection client) => _cache.Remove(client);

    HardwareInfoExpression Parse(ClientConnection client, string text)
    {
        if (!_cache.TryGetValue(client, out var perClient)) _cache[client] = perClient = new(StringComparer.Ordinal);
        if (perClient.TryGetValue(text, out var cached)) return cached;
        var expr = string.IsNullOrWhiteSpace(text) ? new HardwareInfoEmptyExpression() : HardwareInfoExpression.Parse(text);
        if (perClient.Count >= MaxCachedExpressions) perClient.Clear();
        perClient[text] = expr;
        return expr;
    }

    public HardwareQueryResponse Query(ClientConnection client, string text)
    {
        var response = new HardwareQueryResponse { Status = ServiceFrame.Ok };
        HardwareInfoExpression expr;
        try
        {
            expr = Parse(client, text);
        }
        catch (Exception ex)
        {
            response.IsValid = false;
            response.Error = Truncate(ex.Message, 255);
            return response;
        }
        response.IsValid = true;
        response.Canonical = expr.ToString() ?? string.Empty;
        response.IsEmpty = expr.IsEmpty;
        response.IsPath = expr is HardwareInfoPathExpression;
        response.IsMatch = expr is HardwareInfoMatchExpression;
        response.IsQuery = expr is HardwareInfoQueryExpression || expr.IsEmpty;
        response.Unit = Truncate(_port.GetUnit(expr), 31);
        if (expr.IsEmpty) return response;

        var preview = new List<HardwareInfoEntry>();
        var candidates = new List<HardwareInfoEntry>();
        try
        {
            if (expr is HardwareInfoPathExpression path)
            {
                // A path as typed is an exact address, but as a suggestion source it's
                // a prefix: one prefix query yields both the dropdown and the exact entry.
                var exact = path.Path ?? string.Empty;
                foreach (var entry in _port.Evaluate(ToPrefixMatch(path)))
                {
                    if (candidates.Count < MaxResults) candidates.Add(entry);
                    if (preview.Count <= MaxResults && string.Equals(entry.Path, exact, StringComparison.Ordinal)) preview.Add(entry);
                }
            }
            else
            {
                preview = _port.Evaluate(expr).Take(MaxResults + 1).ToList();
            }
        }
        catch
        {
            // Mirrors the old editor: an expression that parses but can't evaluate
            // (e.g. a path with regex syntax in it) shows no results, not an error.
            preview.Clear();
            candidates.Clear();
        }
        response.HasMore = preview.Count > MaxResults;
        response.Results = preview.Take(MaxResults).Select(ToWire).ToArray();
        response.Candidates = candidates.Select(ToWire).ToArray();
        return response;
    }

    /// <summary>Everything the suggestion menu offers, with each suggestion already applied.</summary>
    public List<Suggestion> Suggest(ClientConnection client, string text)
    {
        var providers = _port.Providers.Where(p => p.IsStarted).Select(p => p.Provider).ToList();
        HardwareInfoExpression current;
        HardwareInfoParseException? parseException = null;
        try
        {
            current = Parse(client, text);
        }
        catch (HardwareInfoParseException ex)
        {
            current = new HardwareInfoEmptyExpression();
            parseException = ex;
        }
        catch (Exception)
        {
            current = new HardwareInfoEmptyExpression();
        }

        List<HardwareInfoEntry> matches;
        try { matches = current.IsEmpty ? [] : _port.Evaluate(current).Take(MaxResults).ToList(); }
        catch { matches = []; }

        var context = new HardwareInfoSuggestionContext(current, matches, parseException, providers);
        var hasExpression = !current.IsEmpty && parseException == null;
        var result = new List<Suggestion>();

        // What each provider offers for the expression as it stands.
        foreach (var provider in providers)
        {
            foreach (var s in SafeSuggestions(() => provider.GetSuggestions(context)))
            {
                var applied = SafeApply(() => provider.ApplySuggestion(context, s.Key));
                result.Add(Make(provider.DisplayName, s, applied?.ToString() ?? string.Empty));
            }
        }

        if (hasExpression)
        {
            // Provider-independent transforms (round/avg/past/...), as one headerless group.
            foreach (var s in SafeSuggestions(() => HardwareInfoSuggestion.GetSuggestions(context)))
            {
                var applied = SafeApply(() => HardwareInfoSuggestion.ApplySuggestion(context, s.Key));
                if (applied != null) result.Add(Make(string.Empty, s, applied.ToString() ?? string.Empty));
            }

            // Union pass: each provider's root suggestions, unioned onto the current expression.
            // An empty expression makes providers offer their root suggestions verbatim.
            var probe = new HardwareInfoSuggestionContext(new HardwareInfoEmptyExpression(), matches, null, providers);
            foreach (var provider in providers)
            {
                foreach (var s in SafeSuggestions(() => provider.GetSuggestions(probe)))
                {
                    var addition = SafeApply(() => provider.ApplySuggestion(probe, s.Key));
                    // Generic wrappers (avg(), round(), ...) come back around an empty node; skip them.
                    if (addition == null || ContainsEmpty(addition)) continue;
                    var union = new HardwareInfoUnionExpression(current.Clone(), addition).ToString() ?? string.Empty;
                    result.Add(Make($"Union w/ {provider.DisplayName}", s, union));
                }
            }
        }
        return result;
    }

    static HardwareInfoExpression ToPrefixMatch(HardwareInfoPathExpression path)
    {
        var text = path.Path;
        if (string.IsNullOrEmpty(text)) return HardwareInfoMatchExpression.MatchAll;
        return new HardwareInfoMatchExpression(new Regex(text + ".*", RegexOptions.Singleline | RegexOptions.CultureInvariant));
    }

    static bool ContainsEmpty(HardwareInfoExpression? expr) => expr switch
    {
        null => true,
        HardwareInfoEmptyExpression => true,
        HardwareInfoUnaryExpression u => ContainsEmpty(u.Expression),
        HardwareInfoBinaryExpression b => ContainsEmpty(b.Left) || ContainsEmpty(b.Right),
        HardwareInfoNAryExpression n => n.Children.Any(ContainsEmpty),
        _ => false
    };

    static IEnumerable<HardwareInfoSuggestion> SafeSuggestions(Func<IEnumerable<HardwareInfoSuggestion>> get)
    {
        try { return get().ToList(); }
        catch { return []; }
    }

    static HardwareInfoExpression? SafeApply(Func<HardwareInfoExpression?> apply)
    {
        try { return apply(); }
        catch { return null; }
    }

    static Suggestion Make(string group, HardwareInfoSuggestion s, string expression) => new()
    {
        Group = Truncate(group, 127),
        Category = Truncate(s.Category ?? string.Empty, 63),
        Action = Truncate(s.Action, 127),
        Description = Truncate(s.Description, 255),
        Expression = expression
    };

    static HardwareEntry ToWire(HardwareInfoEntry e)
    {
        float value;
        try { value = e.Value; } catch { value = float.NaN; }
        return new HardwareEntry { Path = Truncate(e.Path ?? string.Empty, 255), Unit = Truncate(e.Unit, 31), Value = value };
    }

    /// <summary>Cuts a string to fit a char[N] field without splitting a character.</summary>
    internal static string Truncate(string value, int maxBytes)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;
        var chars = value.AsSpan();
        while (System.Text.Encoding.UTF8.GetByteCount(chars) > maxBytes) chars = chars[..^1];
        return chars.ToString();
    }
}
