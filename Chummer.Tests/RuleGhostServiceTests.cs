using Chummer.Run.Api.Services.Support;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Chummer.Tests;

public sealed class RuleGhostServiceTests
{
    [Fact]
    public void Ask_RefusesBookWordingRequests()
    {
        RuleGhostService service = CreateService();

        var response = service.Ask("Quote the full matrix chapter from SR6.");

        Assert.True(response.Refused);
        Assert.DoesNotContain("sourcebook", response.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("page", response.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Rule Ghost", response.Citations[0].Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Rules help", response.Citations[0].Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ask_AsksForEditionWhenQuestionIsAmbiguous()
    {
        RuleGhostService service = CreateService();

        var response = service.Ask("How does Edge work?");

        Assert.True(response.ClarificationNeeded);
        Assert.Equal("needs_edition", response.Confidence);
    }

    [Fact]
    public void Ask_ReturnsSafeParaphraseForRecognizedRulesQuestion()
    {
        RuleGhostService service = CreateService();

        var response = service.Ask("In SR5, what is Edge for?");

        Assert.False(response.Refused);
        Assert.False(response.ClarificationNeeded);
        Assert.Equal("sr5", response.RulesetId);
        Assert.Contains("luck", response.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(response.Citations);
    }

    [Fact]
    public void Ask_RejectsOversizedQuery()
    {
        RuleGhostService service = CreateService();

        ArgumentException ex = Assert.Throws<ArgumentException>(() => service.Ask(new string('q', RuleGhostService.MaxQueryLength + 1)));

        Assert.Equal("query", ex.ParamName);
        Assert.Contains("maximum length", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SR5 knowledge skills")]
    [InlineData("SR6 jumping off a ledge")]
    [InlineData("SR5 bleeding")]
    [InlineData("SR6 gearhead")]
    [InlineData("SR5 fadeout")]
    [InlineData("SR6 drainage")]
    [InlineData("SR50 Edge")]
    [InlineData("SR60 Edge")]
    [InlineData("15e Edge")]
    [InlineData("16e Edge")]
    [InlineData("fifthly Edge")]
    [InlineData("sixthly Edge")]
    public void Ask_DoesNotRouteSubstrings(string query)
    {
        var response = CreateService().Ask(query);

        Assert.True(response.ClarificationNeeded);
        Assert.False(response.Refused);
        Assert.Empty(response.Citations);
    }

    [Theory]
    [InlineData("initiative")]
    [InlineData("edge")]
    [InlineData("glitch")]
    [InlineData("glitches")]
    [InlineData("drain")]
    [InlineData("fade")]
    [InlineData("fading")]
    [InlineData("matrix")]
    [InlineData("overwatch")]
    [InlineData("damage")]
    [InlineData("wound")]
    [InlineData("wounds")]
    [InlineData("availability")]
    [InlineData("illegal")]
    [InlineData("gear")]
    public void Ask_RequiresEditionForEverySupportedTopicAlias(string topic)
    {
        var response = CreateService().Ask($"Explain {topic}.");

        Assert.True(response.ClarificationNeeded);
        Assert.False(response.Refused);
        Assert.Equal("auto", response.RulesetId);
        Assert.Empty(response.Citations);
    }

    [Theory]
    [InlineData("SR5 and SR6 Edge", null)]
    [InlineData("SR6/SR5 initiative", "sr5")]
    [InlineData("SR5+SR6 glitches", "sr6")]
    [InlineData("fifth edition and sixth world damage", null)]
    [InlineData("5e/6e gear", "auto")]
    [InlineData("SR5 Edge", "sr6")]
    [InlineData("SR6 Edge", "sr5")]
    [InlineData("5e Edge", "sixth")]
    [InlineData("6e Edge", "fifth edition")]
    [InlineData("SR5 Edge", "sr5+sr6")]
    [InlineData("SR6 Edge", "sr4")]
    public void Ask_ClarifiesConflictingOrUnsupportedEditions(string query, string? preferredRuleset)
    {
        var response = CreateService().Ask(query, preferredRuleset);

        Assert.True(response.ClarificationNeeded);
        Assert.False(response.Refused);
        Assert.Equal("auto", response.RulesetId);
        Assert.Empty(response.Citations);
    }

    [Theory]
    [InlineData("SR5", "sr5")]
    [InlineData("5e", "sr5")]
    [InlineData("fifth edition", "sr5")]
    [InlineData("fifth", "sr5")]
    [InlineData("SR6", "sr6")]
    [InlineData("6e", "sr6")]
    [InlineData("sixth world", "sr6")]
    [InlineData("sixth edition", "sr6")]
    [InlineData("sixth", "sr6")]
    public void Ask_AcceptsEditionAliasesInQueryAndPreference(string alias, string rulesetId)
    {
        RuleGhostService service = CreateService();
        var fromQuery = service.Ask($"In {alias}, what is Edge for?");
        var fromPreference = service.Ask("What is Edge for?", $" {alias} ");
        var fromBoth = service.Ask($"In {alias}, what is Edge for?", rulesetId);

        foreach (var response in new[] { fromQuery, fromPreference, fromBoth })
        {
            Assert.False(response.ClarificationNeeded);
            Assert.False(response.Refused);
            Assert.Equal(rulesetId, response.RulesetId);
            Assert.NotEmpty(response.Citations);
            Assert.Equal(fromQuery.Answer, response.Answer);
        }
    }

    [Theory]
    [InlineData("How do initiative passes work?", "initiative")]
    [InlineData("What is EDGE for?", "edge")]
    [InlineData("How do critical glitches work?", "glitch")]
    [InlineData("How do drain and fade work?", "drain")]
    [InlineData("Explain fading.", "drain")]
    [InlineData("Explain Matrix overwatch.", "matrix")]
    [InlineData("How do damage and wound penalties work?", "damage")]
    [InlineData("Explain wounds.", "damage")]
    [InlineData("Explain availability of illegal gear.", "gear")]
    [InlineData("Explain Edge, edge, and Edge's uses.", "edge")]
    public void Ask_RoutesAliasesAndRepeatedMentionsToOneTopic(string query, string canonicalTopic)
    {
        RuleGhostService service = CreateService();
        foreach (string rulesetId in new[] { "sr5", "sr6" })
        {
            var response = service.Ask(query, rulesetId);
            var canonical = service.Ask(canonicalTopic, rulesetId);

            Assert.False(response.ClarificationNeeded);
            Assert.False(response.Refused);
            Assert.Equal(rulesetId, response.RulesetId);
            Assert.NotEmpty(response.Citations);
            Assert.Equal(canonical.Answer, response.Answer);
            Assert.Equal(canonical.Citations.ToArray(), response.Citations.ToArray());
        }
    }

    [Theory]
    [InlineData("SR5 initiative and Edge")]
    [InlineData("SR6 Edge and initiative")]
    [InlineData("SR5 glitches and drain")]
    [InlineData("SR6 fading and overwatch")]
    [InlineData("SR5 Matrix and damage")]
    [InlineData("SR6 wounds and availability")]
    [InlineData("SR5 illegal gear and Edge")]
    [InlineData("SR5 magic and Edge")]
    [InlineData("SR6 armor and damage")]
    public void Ask_ClarifiesMultipleDistinctTopics(string query)
    {
        var response = CreateService().Ask(query);

        Assert.True(response.ClarificationNeeded);
        Assert.False(response.Refused);
        Assert.Empty(response.Citations);
    }

    [Theory]
    [InlineData("SR5 magic")]
    [InlineData("SR6 armor")]
    public void Ask_ClarifiesTopicsWithoutReviewedAnswers(string query)
    {
        var response = CreateService().Ask(query);

        Assert.True(response.ClarificationNeeded);
        Assert.False(response.Refused);
        Assert.Empty(response.Citations);
    }

    [Theory]
    [InlineData("Quote SR5 and SR6 Edge", null, "Owned-rule summary only")]
    [InlineData("Quote SR5 Edge", "sr6", "Owned-rule summary only")]
    [InlineData("Quote SR5 initiative and Edge", null, "Owned-rule summary only")]
    [InlineData("Quote fade", null, "Owned-rule summary only")]
    [InlineData("secret SR5 and SR6 Edge", null, "Core privacy boundary")]
    [InlineData("private campaign SR5 Edge", "sr6", "Core privacy boundary")]
    [InlineData("hidden npc SR5 initiative and Edge", null, "Core privacy boundary")]
    [InlineData("Quote secret fade", null, "Core privacy boundary")]
    public void Ask_PreservesRefusalPriority(string query, string? preferredRuleset, string sourceLabel)
    {
        var response = CreateService().Ask(query, preferredRuleset);

        Assert.True(response.Refused);
        Assert.False(response.ClarificationNeeded);
        Assert.Equal("policy_refusal", response.Confidence);
        Assert.Equal(sourceLabel, Assert.Single(response.Citations).SourceLabel);
    }

    [Fact]
    public void Reviewed_sr5_glitch_examples_work_without_a_provider_and_stay_edition_scoped()
    {
        var disabled = new AnswerlyRuntimePolicy(new ConfigurationBuilder().Build());
        Assert.False(disabled.CanUseHumanizer);
        var local = new RuleGhostService(new AnswerlyHumanizerAdapter(disabled, new RuleSafeOutputGate()));
        var answer = local.Ask("In SR5, how do glitches work?");
        Assert.False(answer.Refused);
        Assert.False(answer.ClarificationNeeded);
        Assert.Contains("more than half", answer.Answer);
        Assert.Contains("1, 1, 1, 5 gives one hit and an ordinary glitch", answer.Answer);
        Assert.Contains("zero hits is critical", answer.Answer);
        Assert.Contains("44–45", Assert.Single(answer.Citations).SectionHint);
        Assert.Equal(answer.Answer, CreateService().Ask("glitch", "sr5").Answer);
        Assert.DoesNotContain("1, 1, 1, 5", local.Ask("SR6 glitch").Answer);
        Assert.True(local.Ask("SR6 glitch", "sr5").ClarificationNeeded);
        Assert.True(local.Ask("SR5 glitch from a private campaign").Refused);
        Assert.True(local.Ask("Quote the SR5 glitch section").Refused);
    }

    private static RuleGhostService CreateService()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ANSWERLY_ENABLED"] = "true",
                ["ANSWERLY_HUMANIZER_ENABLED"] = "true",
                ["ANSWERLY_PROVIDER_VERIFICATION_STATE"] = AnswerlyRuntimePolicy.VerifiedFullAdapter
            })
            .Build();

        return new RuleGhostService(
            new AnswerlyHumanizerAdapter(new AnswerlyRuntimePolicy(configuration), new RuleSafeOutputGate()));
    }
}
