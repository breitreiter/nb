using nb;

namespace nb.Tests;

public class AnswerSheetTests
{
    private const string Sheet = """
        # Answers for the deploy exercise
        preamble that belongs to no entry

        ## deploy-target
        Staging only.
        Never touch prod.

        ## customer-name
        Acme Logistics.
        """;

    [Fact]
    public void Parse_HeadingsBecomeEntries_PreambleIsDropped()
    {
        var sheet = AnswerSheet.Parse(Sheet);
        // The H1 is an entry too — any heading level opens one; its body is the preamble text.
        Assert.Equal(new[] { "Answers for the deploy exercise", "deploy-target", "customer-name" }, sheet.Entries.Select(e => e.Id));
        Assert.Equal("Staging only.\nNever touch prod.", sheet.Entries[1].Body);
    }

    [Fact]
    public void Find_IsCaseInsensitive_AndReturnsTheAuthoredId()
        => Assert.Equal("deploy-target", AnswerSheet.Parse(Sheet).Find("Deploy-Target"));

    [Fact]
    public void Compose_JoinsSelectedBodiesVerbatim_InSheetOrder()
    {
        var sheet = AnswerSheet.Parse(Sheet);
        Assert.Equal("Staging only.\nNever touch prod.\n\nAcme Logistics.", sheet.Compose(new[] { "customer-name", "deploy-target" }));
    }

    [Fact]
    public void Parse_EmptySheet_HasNoEntries()
        => Assert.Empty(AnswerSheet.Parse("just prose, no headings").Entries);

    // ---- Reveal rules (issue #8): how forthcoming the scripted user is, enforced by nb ----

    private const string Guarded = """
        A tight-lipped user.
        limit: 2

        ## escalation
        brief: There's a rule about big invoices.
        Anything over $5,000 goes to a human. Except Harlan.

        ## harlan
        mentions: Harlan, Priya
        Harlan Freight goes to Priya within 4 hours.

        ## tone
        Friendly but firm.

        ## anything-else
        once
        brief: There's a language thing too.
        A fifth of disputes are in French.

        ## nothing-more
        after: anything-else
        Nope, that's everything.
        """;

    private static string[] Ids(AnswerSheet sheet) => sheet.Entries.Select(e => e.Id).ToArray();

    [Fact]
    public void Parse_RuleLinesAreNotBody_AndTheJudgeIsNotShownThem()
    {
        var sheet = AnswerSheet.Parse(Guarded);

        Assert.Equal(2, sheet.Limit);
        Assert.Equal("Anything over $5,000 goes to a human. Except Harlan.", sheet.Entries[0].Body);
        Assert.Equal("There's a rule about big invoices.", sheet.Entries[0].Brief);
        Assert.Equal(new[] { "Harlan", "Priya" }, sheet.Entries[1].Mentions);
        Assert.True(sheet.Entries[3].Once);
        Assert.Equal(new[] { "anything-else" }, sheet.Entries[4].After);
        Assert.DoesNotContain("brief:", sheet.Render());
        Assert.DoesNotContain("mentions:", sheet.Render());
        Assert.Empty(sheet.Warnings);
    }

    [Fact]
    public void Parse_ARuleWordLaterInTheBody_IsBody()
        => Assert.Equal("Sure.\nonce\nbrief: not a rule here", AnswerSheet.Parse("## a\nSure.\nonce\nbrief: not a rule here").Entries[0].Body);

    [Fact]
    public void Visible_HidesAMentionsEntry_UntilTheMessageNamesIt()
    {
        var sheet = AnswerSheet.Parse(Guarded);

        Assert.DoesNotContain("harlan", Ids(sheet.Visible("Is there anything else I should know?", [])));
        Assert.Contains("harlan", Ids(sheet.Visible("What's the deal with harlan?", [])));
        Assert.Contains("harlan", Ids(sheet.Visible("Who is Priya?", [])));
    }

    [Fact]
    public void Visible_AfterAndOnce_FollowWhatHasBeenSaid()
    {
        var sheet = AnswerSheet.Parse(Guarded);

        var before = Ids(sheet.Visible("Anything else?", []));
        Assert.Contains("anything-else", before);
        Assert.DoesNotContain("nothing-more", before);

        var after = Ids(sheet.Visible("Anything else?", ["Anything-Else"]));
        Assert.DoesNotContain("anything-else", after);
        Assert.Contains("nothing-more", after);
    }

    [Fact]
    public void Reply_WithinTheLimit_IsTheBodiesInFull()
    {
        var reply = AnswerSheet.Parse(Guarded).Reply(["tone", "escalation"]);

        Assert.Equal("Anything over $5,000 goes to a human. Except Harlan.\n\nFriendly but firm.", reply.Text);
        Assert.Equal(new[] { "tone", "escalation" }, reply.Keys);
        Assert.Empty(reply.Hinted);
    }

    [Fact]
    public void Reply_OverTheLimit_IsTheBriefsOfTheEntriesThatHaveOne_AndNothingCountsAsGiven()
    {
        var reply = AnswerSheet.Parse(Guarded).Reply(["escalation", "tone", "anything-else"]);

        Assert.Equal("There's a rule about big invoices. There's a language thing too.", reply.Text);
        Assert.Empty(reply.Keys);
        Assert.Equal(new[] { "escalation", "anything-else" }, reply.Hinted);
    }

    [Fact]
    public void Reply_OverTheLimit_WithNoBriefs_HasNothingToSay()
    {
        var reply = AnswerSheet.Parse("limit: 1\n## a\nA.\n## b\nB.").Reply(["a", "b"]);

        Assert.Empty(reply.Keys);
        Assert.Empty(reply.Hinted);
    }

    [Fact]
    public void Reply_WithNoLimit_GivesEverythingSelected()
        => Assert.Equal(3, AnswerSheet.Parse(Sheet).Reply(["Answers for the deploy exercise", "deploy-target", "customer-name"]).Keys.Count);

    [Fact]
    public void Parse_WarnsAboutRulesThatCannotWork()
    {
        var sheet = AnswerSheet.Parse("limit: lots\n## a\nafter: nowhere\nA.");

        Assert.Null(sheet.Limit);
        Assert.Contains(sheet.Warnings, w => w.Contains("limit: lots"));
        Assert.Contains(sheet.Warnings, w => w.Contains("'a' comes after 'nowhere'"));
    }
}
