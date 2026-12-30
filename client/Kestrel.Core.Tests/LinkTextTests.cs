using Kestrel.Core.Text;
using Xunit;

namespace Kestrel.Core.Tests;

public class LinkTextTests
{
    [Fact]
    public void SplitsHttpAndHttpsLinks()
    {
        var parts = TextLinks.Split("See https://example.com/a?b=1#c and http://example.org. Done");
        Assert.Collection(parts,
            p => { Assert.Equal("See ", p.Text); Assert.Null(p.Url); },
            p =>
            {
                Assert.Equal("https://example.com/a?b=1#c", p.Text);
                Assert.Equal("https://example.com/a?b=1#c", p.Url);
            },
            p => { Assert.Equal(" and ", p.Text); Assert.Null(p.Url); },
            p => { Assert.Equal("http://example.org", p.Text); Assert.Equal("http://example.org", p.Url); },
            p => { Assert.Equal(". Done", p.Text); Assert.Null(p.Url); });
    }

    [Fact]
    public void KeepsBalancedParenthesesAndTrimsExtraClosingMarks()
    {
        var balanced = TextLinks.Split("(https://example.com/a_(b))");
        Assert.Collection(balanced,
            p => { Assert.Equal("(", p.Text); Assert.Null(p.Url); },
            p => { Assert.Equal("https://example.com/a_(b)", p.Text); Assert.Equal("https://example.com/a_(b)", p.Url); },
            p => { Assert.Equal(")", p.Text); Assert.Null(p.Url); });

        var extra = TextLinks.Split("Link https://example.com/x).");
        Assert.Collection(extra,
            p => { Assert.Equal("Link ", p.Text); Assert.Null(p.Url); },
            p => { Assert.Equal("https://example.com/x", p.Text); Assert.Equal("https://example.com/x", p.Url); },
            p => { Assert.Equal(").", p.Text); Assert.Null(p.Url); });
    }

    [Fact]
    public void SplitsAdjacentLinksAndKeepsApostrophes()
    {
        var adjacent = TextLinks.Split("https://a.com,https://b.com");
        Assert.Collection(adjacent,
            p => { Assert.Equal("https://a.com", p.Text); Assert.Equal("https://a.com", p.Url); },
            p => { Assert.Equal(",", p.Text); Assert.Null(p.Url); },
            p => { Assert.Equal("https://b.com", p.Text); Assert.Equal("https://b.com", p.Url); });

        var quoted = TextLinks.Split("'https://example.com/O'Brien'");
        Assert.Collection(quoted,
            p => { Assert.Equal("'", p.Text); Assert.Null(p.Url); },
            p => { Assert.Equal("https://example.com/O'Brien", p.Text); Assert.Equal("https://example.com/O'Brien", p.Url); },
            p => { Assert.Equal("'", p.Text); Assert.Null(p.Url); });

        var query = Assert.Single(TextLinks.Split("https://example.com/search?q=one,two!three"));
        Assert.Equal("https://example.com/search?q=one,two!three", query.Url);
    }

    [Fact]
    public void RejectsOtherSchemesBareSchemesAndLinksInsideWords()
    {
        var inputs = new[]
        {
            "ftp://example.com",
            "https://",
            "http://",
            "file:///C:/secret",
            "javascript:alert(1)",
            "mailto:user@example.com",
            "abchttps://example.com",
        };
        foreach (var text in inputs)
        {
            var part = Assert.Single(TextLinks.Split(text));
            Assert.Equal(text, part.Text);
            Assert.Null(part.Url);
        }
    }

    [Fact]
    public void HandlesUppercaseSchemesAndEmptyText()
    {
        var part = Assert.Single(TextLinks.Split("HTTP://EXAMPLE.COM"));
        Assert.Equal("HTTP://EXAMPLE.COM", part.Text);
        Assert.Equal("HTTP://EXAMPLE.COM", part.Url);
        Assert.Empty(TextLinks.Split(""));
        Assert.Empty(TextLinks.Split(null));
        Assert.True(TextLinks.IsWebUrl("https://example.com/path"));
        Assert.False(TextLinks.IsWebUrl("ftp://example.com"));
    }
}
