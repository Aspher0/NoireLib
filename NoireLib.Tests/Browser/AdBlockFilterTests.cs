using FluentAssertions;
using NoireDraw3DDemoPlugin.Browser.Host.Shields;
using Xunit;

namespace NoireLib.Tests;

/// <summary>The demo browser's EasyList fallback against real-looking URLs: what blocks, what is spared, what hides.</summary>
public class AdBlockFilterTests
{
    private static AdBlockFilter Parse(params string[] lines) => AdBlockFilter.Parse(lines);

    [Fact]
    public void AHostRule_BlocksTheHostAndItsSubdomains_NotALookalike()
    {
        var f = Parse("||doubleclick.net^");

        f.ShouldBlock("https://ad.doubleclick.net/ddm/adj/x", "https://news.example.com/", AdBlockResource.Script).Should().BeTrue();
        f.ShouldBlock("https://doubleclick.net/", "https://news.example.com/", AdBlockResource.Image).Should().BeTrue();
        f.ShouldBlock("https://notdoubleclick.net/x", "https://news.example.com/", AdBlockResource.Image).Should().BeFalse();
        f.ShouldBlock("https://example.com/doubleclick.net/", "https://news.example.com/", AdBlockResource.Image).Should().BeFalse();
    }

    [Fact]
    public void ASubstringRule_MatchesAnywhere_WithWildcardsAndSeparators()
    {
        var f = Parse("/adsbygoogle.", "*/banners/*^", "|https://cdn.example.com/x|");

        f.ShouldBlock("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js", "https://a.com/", AdBlockResource.Script).Should().BeTrue();
        f.ShouldBlock("https://static.site.org/banners/top.png", "https://site.org/", AdBlockResource.Image).Should().BeTrue();
        f.ShouldBlock("https://static.site.org/banners", "https://site.org/", AdBlockResource.Image).Should().BeFalse();
        f.ShouldBlock("https://cdn.example.com/x", "https://a.com/", AdBlockResource.Other).Should().BeTrue();
        f.ShouldBlock("https://cdn.example.com/xy", "https://a.com/", AdBlockResource.Other).Should().BeFalse("anchored at the end");
    }

    [Fact]
    public void AnException_Wins()
    {
        var f = Parse("||ads.example.com^", "@@||ads.example.com/allowed.js");

        f.ShouldBlock("https://ads.example.com/tracker.js", "https://example.com/", AdBlockResource.Script).Should().BeTrue();
        f.ShouldBlock("https://ads.example.com/allowed.js", "https://example.com/", AdBlockResource.Script).Should().BeFalse();
    }

    [Fact]
    public void TypeOptions_LimitTheRule()
    {
        var f = Parse("||cdn.example.com^$script", "||stats.example.com^$~image");

        f.ShouldBlock("https://cdn.example.com/a.js", "https://x.com/", AdBlockResource.Script).Should().BeTrue();
        f.ShouldBlock("https://cdn.example.com/a.png", "https://x.com/", AdBlockResource.Image).Should().BeFalse();
        f.ShouldBlock("https://stats.example.com/a.png", "https://x.com/", AdBlockResource.Image).Should().BeFalse();
        f.ShouldBlock("https://stats.example.com/a", "https://x.com/", AdBlockResource.XmlHttpRequest).Should().BeTrue();
    }

    [Fact]
    public void ThirdPartyAndDomainOptions_ReadTheDocument()
    {
        var f = Parse("||analytics.example.com^$third-party", "||promo.example.com^$domain=shop.example.com|~admin.shop.example.com");

        f.ShouldBlock("https://analytics.example.com/x", "https://www.example.com/", AdBlockResource.Script).Should().BeFalse("same site");
        f.ShouldBlock("https://analytics.example.com/x", "https://other.org/", AdBlockResource.Script).Should().BeTrue();
        f.ShouldBlock("https://promo.example.com/x", "https://shop.example.com/", AdBlockResource.Image).Should().BeTrue();
        f.ShouldBlock("https://promo.example.com/x", "https://admin.shop.example.com/", AdBlockResource.Image).Should().BeFalse();
        f.ShouldBlock("https://promo.example.com/x", "https://news.example.com/", AdBlockResource.Image).Should().BeFalse();
    }

    [Fact]
    public void TheSite_IsTheRegistrableDomain()
    {
        AdBlockFilter.SiteOf("a.b.example.co.uk").Should().Be("example.co.uk");
        AdBlockFilter.SiteOf("cdn.example.com").Should().Be("example.com");
        AdBlockFilter.SiteOf("example.com").Should().Be("example.com");
        AdBlockFilter.HostOfUrl("https://user@Host.Example.com:8443/p?q#f").Should().Be("host.example.com");
    }

    [Fact]
    public void ARegexRule_Matches()
    {
        var f = Parse("/^https?:\\/\\/[a-z0-9]{6,}\\.example\\.net\\//");

        f.ShouldBlock("https://abcdef12.example.net/x", "https://a.com/", AdBlockResource.Script).Should().BeTrue();
        f.ShouldBlock("https://ab.example.net/x", "https://a.com/", AdBlockResource.Script).Should().BeFalse();
    }

    [Fact]
    public void RulesTheMatcherCannotHonour_AreDroppedWhole()
    {
        var f = Parse("||example.com^$redirect=noopjs", "||example.com^$csp=script-src", "example.com##+js(nowoif)", "example.com#?#.a:has(.b)");

        f.RuleCount.Should().Be(0);
        f.Skipped.Should().Be(4);
        f.ShouldBlock("https://example.com/", "https://x.com/", AdBlockResource.Script).Should().BeFalse();
    }

    [Fact]
    public void CosmeticRules_ApplyGenerically_PerDomain_AndAreLiftedByExceptions()
    {
        var f = Parse("##.ad-banner", "example.com##.promo", "~example.com##.only-elsewhere", "news.example.com#@#.ad-banner");

        f.CosmeticSelectors("https://www.example.com/").Should().BeEquivalentTo(".ad-banner", ".promo");
        f.CosmeticSelectors("https://news.example.com/").Should().BeEquivalentTo(".promo");
        f.CosmeticSelectors("https://other.org/").Should().BeEquivalentTo(".ad-banner", ".only-elsewhere");
    }

    [Fact]
    public void AnElementHideException_TurnsHidingOffForTheSite()
    {
        var f = Parse("##.ad", "@@||example.com^$elemhide");

        f.CosmeticSelectors("https://example.com/page").Should().BeEmpty();
        f.CosmeticSelectors("https://other.org/").Should().ContainSingle(".ad");
    }

    [Fact]
    public void ATokenRule_StillMatches_WhenTheUrlTokenIsLonger()
    {
        // "/ads/" alone would be a regex (it starts and ends with a slash); "/ads/*" is a plain pattern.
        var f = Parse("banner", "/ads/*");

        f.ShouldBlock("https://x.com/adbanner.png", "https://y.com/", AdBlockResource.Image).Should().BeTrue("an unbounded run is not a whole-token index");
        f.ShouldBlock("https://x.com/ads/a.js", "https://y.com/", AdBlockResource.Script).Should().BeTrue();
        f.ShouldBlock("https://x.com/loads/a.js", "https://y.com/", AdBlockResource.Script).Should().BeFalse();
    }

    [Fact]
    public void TheDocumentItself_IsNeverBlocked_ByTheHost()
    {
        var f = Parse("||example.com^");
        // The host only asks for non-document resources; the filter itself answers for any type.
        f.ShouldBlock("https://example.com/", "https://example.com/", AdBlockResource.Document).Should().BeTrue();
    }
}
