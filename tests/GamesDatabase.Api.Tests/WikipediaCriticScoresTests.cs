using GamesDatabase.Api.Common;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>The score of a copy's own platform is read only where an article states that platform plainly.</summary>
public sealed class WikipediaCriticScoresTests
{
    private static string Article(string scores, string platforms = "[[Windows]], [[PlayStation 5]]") =>
        "{{Infobox video game\n| title = Amber Trail\n| platforms = " + platforms + "\n| genre = Role-playing\n}}\n== Reception ==\n{{Video game reviews\n" + scores + "\n| OC = 72% recommend<ref name=\"OC\"/>\n| PCGUS = 59/100\n}}\nText.\n== References ==\n";
    private static Dictionary<string, int> Read(string article) => WikipediaCriticScores.Read(article).ToDictionary(pair => pair.Key, pair => pair.Value.Value);

    [Theory]
    [InlineData("| MC = (PC) 78/100<ref name=\"MC\"/><br />(NS2) 56/100", 78, 56)]
    [InlineData("| MC = PC: 78/100<br>NS2: 56/100", 78, 56)]
    [InlineData("| MC = 78/100 (PC)<br/>56/100 ({{abbr|NS2|Nintendo Switch 2}})", 78, 56)]
    [InlineData("| MC = {{abbr|Win|Windows}}: 78/100{{efn|Based on 60 reviews}}<br />{{abbr|NS2|Nintendo Switch 2}}: 56/100{{r|MC}}", 78, 56)]
    [InlineData("| MC_PC = 78/100\n| MC_NS2 = 56/100", 78, 56)]
    public void Every_usual_spelling_keeps_each_platform_with_its_own_score(string scores, int pc, int switch2)
    {
        var read = Read(Article(scores));
        Assert.Equal(pc, read["pc"]); Assert.Equal(switch2, read["switch2"]); Assert.Equal(2, read.Count);
    }

    [Fact]
    public void A_score_without_a_platform_uses_its_own_reference_even_when_it_is_defined_elsewhere()
    {
        var article = Article("| MC = 81/100<ref name=\"MC\"/>") + "<ref name=\"MC\">{{cite web |url=https://www.metacritic.com/game/amber-trail/critic-reviews/?platform=playstation-5 |title=Reviews}}</ref>";
        var score = Assert.Single(WikipediaCriticScores.Read(article));
        Assert.Equal("ps5", score.Key); Assert.Equal(new(81, "https://www.metacritic.com/game/amber-trail/critic-reviews/?platform=playstation-5"), score.Value);
    }

    [Fact]
    public void A_score_without_a_platform_is_only_accepted_when_the_game_never_left_the_computer()
    {
        Assert.Equal(74, Assert.Single(Read(Article("| MC = 74/100<ref name=mc/>", "{{ubl|[[Windows]]|[[Linux]]|[[macOS]]}}"))).Value);
        Assert.Empty(Read(Article("| MC = 74/100<ref name=mc/>")));
    }

    [Theory]
    [InlineData("| MC = PC (''Definitive Edition''): 90/100")]
    [InlineData("| MC = PC: 90/100<br>PC: 71/100")]
    [InlineData("| MC = (PC) TBD/100")]
    [InlineData("| MC = <!-- PC: 90/100 -->")]
    [InlineData("| MC = PC: 101/100")]
    [InlineData("| OC2 = 90/100")]
    public void Another_edition_a_contradiction_or_no_number_is_never_a_score(string scores) => Assert.Empty(Read(Article(scores)));

    [Fact]
    public void The_game_comes_before_its_expansion_and_an_unclosed_brace_does_not_hide_it()
    {
        Assert.Equal(78, Read(Article("| MC = (PC) 78/100") + "=== Expansion ===\n{{Video game reviews\n| MC = (PC) 91/100\n}}\n")["pc"]);
        Assert.Equal(69, Read(Article("| MC = (PC) 69/100\n| GRadar = {{rating|3|5"))["pc"]);
        Assert.Empty(Read("An article without a table."));
    }
}
