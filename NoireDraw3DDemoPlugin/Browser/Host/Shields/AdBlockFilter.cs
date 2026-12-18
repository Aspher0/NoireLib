using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace NoireDraw3DDemoPlugin.Browser.Host.Shields;

// What a request is for, in EasyList's own vocabulary.
internal enum AdBlockResource
{
    Other = 0,
    Document = 1,
    SubDocument = 2,
    Script = 3,
    Stylesheet = 4,
    Image = 5,
    Font = 6,
    Media = 7,
    XmlHttpRequest = 8,
    WebSocket = 9,
    Ping = 10,
    Object = 11,
}

// An EasyList filter set: network rules decide requests, cosmetic rules hide elements. Parsed once, matched per
// request. Rules the syntax does not cover ($redirect, $csp, $removeparam, scriptlets, procedural cosmetics) are
// dropped at parse time and counted, never half-applied.
internal sealed class AdBlockFilter
{
    private sealed class Rule
    {
        public string Pattern = string.Empty;
        public bool Exception;
        public bool AnchorHost;       // ||
        public bool AnchorStart;      // |
        public bool AnchorEnd;        // |
        public bool IsRegex;
        public bool MatchCase;
        public bool? ThirdParty;      // null = either
        public int TypeMask;          // 0 = every type
        public int TypeExcludeMask;
        public string[]? Domains;
        public string[]? ExcludedDomains;
        public bool ElementHideException; // @@...$elemhide / $generichide
        private Regex? regex;

        public Regex Regex => regex ??= new Regex(IsRegex ? Pattern : ToRegex(Pattern, AnchorHost, AnchorStart, AnchorEnd),
            (MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));
    }

    private const int MinTokenLength = 4;

    private readonly Dictionary<string, List<Rule>> byHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Rule>> byToken = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Rule> generic = new();
    private readonly List<string> genericHide = new();
    private readonly Dictionary<string, List<string>> hideByDomain = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> unhideByDomain = new(StringComparer.OrdinalIgnoreCase);

    public int RuleCount { get; private set; }

    public int CosmeticCount { get; private set; }

    public int Skipped { get; private set; }

    public static AdBlockFilter Parse(IEnumerable<string> lines)
    {
        var filter = new AdBlockFilter();
        foreach (var raw in lines)
            filter.Add(raw);
        return filter;
    }

    public void Add(string raw)
    {
        var line = raw.Trim();
        if (line.Length == 0 || line[0] == '!' || line[0] == '[')
            return;

        var hide = line.IndexOf("##", StringComparison.Ordinal);
        var unhide = line.IndexOf("#@#", StringComparison.Ordinal);
        if (unhide >= 0 && (hide < 0 || unhide < hide))
        {
            AddCosmetic(line[..unhide], line[(unhide + 3)..], exception: true);
            return;
        }

        if (hide >= 0)
        {
            // Extended (procedural) and scriptlet rules are not CSS.
            if (line.Length > hide + 2 && (line[hide + 2] == '+' || line[hide + 2] == '^' || line[hide + 2] == '$'))
            {
                Skipped++;
                return;
            }

            AddCosmetic(line[..hide], line[(hide + 2)..], exception: false);
            return;
        }

        if (line.Contains("#?#", StringComparison.Ordinal) || line.Contains("#$#", StringComparison.Ordinal))
        {
            Skipped++;
            return;
        }

        if (TryParseNetwork(line, out var rule))
            Index(rule);
        else
            Skipped++;
    }

    private void AddCosmetic(string domains, string selector, bool exception)
    {
        selector = selector.Trim();
        if (selector.Length == 0)
            return;

        CosmeticCount++;
        if (domains.Length == 0)
        {
            if (!exception)
                genericHide.Add(selector);
            return;
        }

        // Only negated domains: the rule is generic everywhere else.
        var anyIncluded = false;
        foreach (var part in domains.Split(','))
        {
            var domain = part.Trim();
            if (domain.Length == 0)
                continue;

            if (domain[0] == '~')
            {
                if (!exception)
                    Get(unhideByDomain, domain[1..]).Add(selector);
                continue;
            }

            anyIncluded = true;
            if (exception)
                Get(unhideByDomain, domain).Add(selector);
            else
                Get(hideByDomain, domain).Add(selector);
        }

        if (!anyIncluded && !exception)
            genericHide.Add(selector);
    }

    private static List<string> Get(Dictionary<string, List<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = new List<string>();
        return list;
    }

    private static HashSet<string> Get(Dictionary<string, HashSet<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var set))
            map[key] = set = new HashSet<string>(StringComparer.Ordinal);
        return set;
    }

    private static bool TryParseNetwork(string line, out Rule rule)
    {
        rule = new Rule();
        var text = line;
        if (text.StartsWith("@@", StringComparison.Ordinal))
        {
            rule.Exception = true;
            text = text[2..];
        }

        // Options follow the last '$' that is not inside a regex.
        var options = -1;
        if (!(text.Length > 1 && text[0] == '/' && text[^1] == '/'))
        {
            options = text.LastIndexOf('$');
            if (options == 0)
                return false;
        }

        if (options > 0)
        {
            if (!ParseOptions(text[(options + 1)..], rule))
                return false;
            text = text[..options];
        }

        if (text.Length > 1 && text[0] == '/' && text[^1] == '/')
        {
            rule.IsRegex = true;
            rule.Pattern = text[1..^1];
            return rule.Pattern.Length > 0;
        }

        if (text.StartsWith("||", StringComparison.Ordinal))
        {
            rule.AnchorHost = true;
            text = text[2..];
        }
        else if (text.StartsWith('|'))
        {
            rule.AnchorStart = true;
            text = text[1..];
        }

        if (text.EndsWith('|'))
        {
            rule.AnchorEnd = true;
            text = text[..^1];
        }

        rule.Pattern = text;
        return text.Length > 0 || rule.TypeMask != 0 || rule.Domains != null;
    }

    private static bool ParseOptions(string options, Rule rule)
    {
        foreach (var raw in options.Split(','))
        {
            var option = raw.Trim();
            if (option.Length == 0)
                continue;

            var negate = option[0] == '~';
            if (negate)
                option = option[1..];

            var eq = option.IndexOf('=');
            var name = eq >= 0 ? option[..eq] : option;
            var value = eq >= 0 ? option[(eq + 1)..] : null;

            switch (name)
            {
                case "third-party" or "3p":
                    rule.ThirdParty = !negate;
                    break;
                case "first-party" or "1p":
                    rule.ThirdParty = negate;
                    break;
                case "match-case":
                    rule.MatchCase = true;
                    break;
                case "important":
                    break;
                case "domain":
                    if (value == null)
                        return false;
                    var include = new List<string>();
                    var exclude = new List<string>();
                    foreach (var d in value.Split('|'))
                    {
                        if (d.Length == 0)
                            continue;
                        if (d[0] == '~')
                            exclude.Add(d[1..]);
                        else
                            include.Add(d);
                    }

                    rule.Domains = include.Count > 0 ? include.ToArray() : null;
                    rule.ExcludedDomains = exclude.Count > 0 ? exclude.ToArray() : null;
                    break;
                case "elemhide" or "generichide" or "ehide" or "ghide":
                    if (!rule.Exception)
                        return false;
                    rule.ElementHideException = true;
                    break;
                case "document" or "doc":
                    Type(rule, AdBlockResource.Document, negate);
                    break;
                case "subdocument" or "frame":
                    Type(rule, AdBlockResource.SubDocument, negate);
                    break;
                case "script":
                    Type(rule, AdBlockResource.Script, negate);
                    break;
                case "stylesheet" or "css":
                    Type(rule, AdBlockResource.Stylesheet, negate);
                    break;
                case "image":
                    Type(rule, AdBlockResource.Image, negate);
                    break;
                case "font":
                    Type(rule, AdBlockResource.Font, negate);
                    break;
                case "media":
                    Type(rule, AdBlockResource.Media, negate);
                    break;
                case "xmlhttprequest" or "xhr":
                    Type(rule, AdBlockResource.XmlHttpRequest, negate);
                    break;
                case "websocket":
                    Type(rule, AdBlockResource.WebSocket, negate);
                    break;
                case "ping" or "beacon":
                    Type(rule, AdBlockResource.Ping, negate);
                    break;
                case "object":
                    Type(rule, AdBlockResource.Object, negate);
                    break;
                case "other":
                    Type(rule, AdBlockResource.Other, negate);
                    break;
                case "popup" or "popunder" or "all" or "badfilter" or "genericblock":
                    return false;
                default:
                    // $redirect, $csp, $removeparam, $header, $method and anything newer: not honoured, so not applied.
                    return false;
            }
        }

        return true;
    }

    private static void Type(Rule rule, AdBlockResource type, bool negate)
    {
        if (negate)
            rule.TypeExcludeMask |= 1 << (int)type;
        else
            rule.TypeMask |= 1 << (int)type;
    }

    private void Index(Rule rule)
    {
        RuleCount++;
        if (rule.IsRegex)
        {
            generic.Add(rule);
            return;
        }

        if (rule.AnchorHost)
        {
            var host = HostOf(rule.Pattern);
            if (host.Length > 0)
            {
                if (!byHost.TryGetValue(host, out var list))
                    byHost[host] = list = new List<Rule>();
                list.Add(rule);
                return;
            }
        }

        var token = LongestToken(rule.Pattern);
        if (token.Length >= MinTokenLength)
        {
            if (!byToken.TryGetValue(token, out var list))
                byToken[token] = list = new List<Rule>();
            list.Add(rule);
            return;
        }

        generic.Add(rule);
    }

    // The host part of a "||host^..." pattern, up to the first separator or wildcard.
    private static string HostOf(string pattern)
    {
        var end = 0;
        while (end < pattern.Length)
        {
            var c = pattern[end];
            if (c == '^' || c == '/' || c == '*' || c == '|' || c == '?' || c == ':')
                break;
            end++;
        }

        return pattern[..end];
    }

    // The longest run of letters and digits that a matching URL must contain as a whole token: one bounded on
    // both sides by a pattern character that cannot be part of a URL token. A run at the pattern's edge or next to
    // a wildcard may continue in the URL ("banner" matches "adbanner"), so it cannot index the rule.
    private static string LongestToken(string pattern)
    {
        var best = string.Empty;
        var start = -1;
        for (var i = 0; i <= pattern.Length; i++)
        {
            var alnum = i < pattern.Length && char.IsAsciiLetterOrDigit(pattern[i]);
            if (alnum)
            {
                if (start < 0)
                    start = i;
                continue;
            }

            if (start >= 0)
            {
                var length = i - start;
                var boundedLeft = start > 0 && pattern[start - 1] != '*';
                var boundedRight = i < pattern.Length && pattern[i] != '*';
                if (boundedLeft && boundedRight && length > best.Length)
                    best = pattern.Substring(start, length);
                start = -1;
            }
        }

        return best;
    }

    // True to block. The document URL is the page the request belongs to, for $domain and $third-party.
    public bool ShouldBlock(string url, string documentUrl, AdBlockResource type)
    {
        if (string.IsNullOrEmpty(url))
            return false;

        var host = HostOfUrl(url);
        var documentHost = HostOfUrl(documentUrl);
        var thirdParty = !SameSite(host, documentHost);

        Rule? blocking = null;
        var scratch = new List<Rule>();
        Candidates(url, host, scratch);
        foreach (var rule in scratch)
        {
            if (!Applies(rule, url, documentHost, thirdParty, type))
                continue;

            if (rule.Exception)
                return false;

            blocking ??= rule;
        }

        return blocking != null;
    }

    // Selectors to hide on a page, or none when an exception lifts element hiding for it.
    public IReadOnlyList<string> CosmeticSelectors(string documentUrl)
    {
        var host = HostOfUrl(documentUrl);
        if (HasElementHideException(documentUrl, host))
            return Array.Empty<string>();

        var unhide = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var label in HostLabels(host))
        {
            if (unhideByDomain.TryGetValue(label, out var set))
                unhide.UnionWith(set);
        }

        foreach (var selector in genericHide)
        {
            if (!unhide.Contains(selector))
                result.Add(selector);
        }

        foreach (var label in HostLabels(host))
        {
            if (!hideByDomain.TryGetValue(label, out var list))
                continue;
            foreach (var selector in list)
            {
                if (!unhide.Contains(selector))
                    result.Add(selector);
            }
        }

        return result;
    }

    private bool HasElementHideException(string documentUrl, string host)
    {
        var scratch = new List<Rule>();
        Candidates(documentUrl, host, scratch);
        foreach (var rule in scratch)
        {
            if (rule.Exception && rule.ElementHideException && Applies(rule, documentUrl, host, false, AdBlockResource.Document))
                return true;
        }

        return false;
    }

    private void Candidates(string url, string host, List<Rule> into)
    {
        foreach (var label in HostLabels(host))
        {
            if (byHost.TryGetValue(label, out var hosted))
                into.AddRange(hosted);
        }

        foreach (var token in UrlTokens(url))
        {
            if (byToken.TryGetValue(token, out var tokened))
                into.AddRange(tokened);
        }

        into.AddRange(generic);
    }

    private static bool Applies(Rule rule, string url, string documentHost, bool thirdParty, AdBlockResource type)
    {
        if (rule.ThirdParty is { } wantThird && wantThird != thirdParty)
            return false;

        var bit = 1 << (int)type;
        if (rule.TypeMask != 0 && (rule.TypeMask & bit) == 0 && !rule.ElementHideException)
            return false;
        if ((rule.TypeExcludeMask & bit) != 0)
            return false;

        if (rule.Domains != null && !DomainMatches(documentHost, rule.Domains))
            return false;
        if (rule.ExcludedDomains != null && DomainMatches(documentHost, rule.ExcludedDomains))
            return false;

        if (rule.Pattern.Length == 0)
            return true;

        try
        {
            return rule.Regex.IsMatch(url);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool DomainMatches(string host, string[] domains)
    {
        foreach (var domain in domains)
        {
            if (host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    // ABP pattern to regex: * any, ^ separator, the anchors as given.
    internal static string ToRegex(string pattern, bool anchorHost, bool anchorStart, bool anchorEnd)
    {
        var sb = new StringBuilder(pattern.Length * 2 + 16);
        if (anchorHost)
            sb.Append(@"^[a-z][a-z0-9+.-]*://(?:[^/?#]*\.)?");
        else if (anchorStart)
            sb.Append('^');

        foreach (var c in pattern)
        {
            switch (c)
            {
                case '*':
                    sb.Append(".*");
                    break;
                case '^':
                    sb.Append(@"(?:[^a-zA-Z0-9_.%-]|$)");
                    break;
                default:
                    if ("\\.+?()[]{}|$".IndexOf(c) >= 0)
                        sb.Append('\\');
                    sb.Append(c);
                    break;
            }
        }

        if (anchorEnd)
            sb.Append('$');
        return sb.ToString();
    }

    internal static string HostOfUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
            return string.Empty;

        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        var start = scheme >= 0 ? scheme + 3 : 0;
        var end = start;
        while (end < url.Length && url[end] != '/' && url[end] != '?' && url[end] != '#')
            end++;

        var authority = url[start..end];
        var at = authority.LastIndexOf('@');
        if (at >= 0)
            authority = authority[(at + 1)..];
        var colon = authority.LastIndexOf(':');
        if (colon >= 0 && authority.IndexOf(']') < colon)
            authority = authority[..colon];
        return authority.ToLowerInvariant();
    }

    // The registrable domain, as far as a short list of two-level suffixes tells it.
    internal static string SiteOf(string host)
    {
        if (host.Length == 0)
            return host;

        var labels = host.Split('.');
        if (labels.Length <= 2)
            return host;

        var last2 = labels[^2] + "." + labels[^1];
        var take = TwoLevelSuffixes.Contains(last2) ? 3 : 2;
        return take >= labels.Length ? host : string.Join('.', labels, labels.Length - take, take);
    }

    private static readonly HashSet<string> TwoLevelSuffixes = new(StringComparer.Ordinal)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk", "co.jp", "ne.jp", "or.jp", "ac.jp", "com.au", "net.au", "org.au",
        "com.br", "com.cn", "com.tw", "co.kr", "co.in", "co.nz", "com.mx", "com.ar", "com.sg", "com.hk",
    };

    private static bool SameSite(string a, string b) => a.Length > 0 && b.Length > 0 && SiteOf(a) == SiteOf(b);

    private static IEnumerable<string> HostLabels(string host)
    {
        var start = 0;
        while (start < host.Length)
        {
            yield return host[start..];
            var dot = host.IndexOf('.', start);
            if (dot < 0)
                yield break;
            start = dot + 1;
        }
    }

    private static IEnumerable<string> UrlTokens(string url)
    {
        var start = -1;
        for (var i = 0; i <= url.Length; i++)
        {
            var alnum = i < url.Length && char.IsAsciiLetterOrDigit(url[i]);
            if (alnum)
            {
                if (start < 0)
                    start = i;
                continue;
            }

            if (start >= 0)
            {
                if (i - start >= MinTokenLength)
                    yield return url.Substring(start, i - start);
                start = -1;
            }
        }
    }
}
