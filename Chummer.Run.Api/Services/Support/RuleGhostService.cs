using System.Text.RegularExpressions;
using Chummer.Control.Contracts.Support;
using Chummer.Run.Api.Contracts;

namespace Chummer.Run.Api.Services.Support;

public sealed class RuleGhostService
{
    public const int MaxQueryLength = 2000;
    public const int MaxPreferredRulesetLength = 16;
    public const int MaxRequestBodyBytes = 16 * 1024;

    private static readonly string[] RefusalTerms = ["quote", "verbatim", "full text", "page ", "chapter ", "table ", "scan", "pdf", "list every"];
    private static readonly string[] PrivateTerms = ["gm only", "secret", "private campaign", "hidden npc", "runner note"];
    private static readonly string[] Sr5Hints = ["sr5", "5e", "fifth edition", "fifth"];
    private static readonly string[] Sr6Hints = ["sr6", "6e", "sixth world", "sixth edition", "sixth"];
    private static readonly (RuleTopic Topic, string[] Aliases)[] Topics =
    [
        (RuleTopic.Initiative, ["initiative"]),
        (RuleTopic.Edge, ["edge"]),
        (RuleTopic.Glitch, ["glitch", "glitches"]),
        (RuleTopic.Backlash, ["drain", "fade", "fading"]),
        (RuleTopic.Matrix, ["matrix", "overwatch"]),
        (RuleTopic.Damage, ["damage", "wound", "wounds"]),
        (RuleTopic.Gear, ["availability", "illegal", "gear"]),
        // These known topics have no reviewed answer and must not be hidden by another match.
        (RuleTopic.Magic, ["magic"]),
        (RuleTopic.Armor, ["armor"])
    ];

    private enum RuleTopic
    {
        Initiative,
        Edge,
        Glitch,
        Backlash,
        Matrix,
        Damage,
        Gear,
        Magic,
        Armor
    }

    private readonly AnswerlyHumanizerAdapter _humanizer;

    public RuleGhostService(AnswerlyHumanizerAdapter humanizer)
    {
        _humanizer = humanizer;
    }

    public RuleGhostResponse Ask(string query, string? preferredRuleset = null)
    {
        string normalized = NormalizeOptional(query, nameof(query), MaxQueryLength) ?? string.Empty;
        string? normalizedPreferredRuleset = NormalizeOptional(preferredRuleset, nameof(preferredRuleset), MaxPreferredRulesetLength);
        string lowered = normalized.ToLowerInvariant();
        string rulesetId = ResolveRuleset(normalizedPreferredRuleset, lowered);

        if (string.IsNullOrWhiteSpace(normalized))
        {
            return Clarify(
                rulesetId,
                "Tell me the edition, the action, and the specific mechanic you want summarized.",
                [
                    "What edition are you using: SR5 or SR6?",
                    "What action are you trying to resolve?",
                    "What part feels unclear right now?"
                ]);
        }

        if (PrivateTerms.Any(lowered.Contains))
        {
            return Refuse(
                rulesetId,
                "I can help with public rules summaries, but I should not infer private campaign state or hidden GM material.",
                "Core privacy boundary",
                "Private campaign and hidden-GM material stays outside support answers.");
        }

        if (RefusalTerms.Any(lowered.Contains))
        {
            return Refuse(
                rulesetId,
                "I can explain the rule in my own words, but I will not reproduce book wording or structured mechanic grids. Ask for the mechanic and edition instead.",
                "Owned-rule summary only",
                "Rules help summarizes owned material instead of reproducing it.");
        }

        if (rulesetId == "auto")
        {
            return Clarify(
                rulesetId,
                "That mechanic changes enough between SR5 and SR6 that I should not guess. Tell me the edition and I will summarize the rule path in plain language.",
                [
                    "Say SR5 or SR6 first.",
                    "Describe the specific action or test.",
                    "Mention whether you want a quick summary or a worked example."
                ]);
        }

        RuleTopic[] topics = Topics
            .Where(item => item.Aliases.Any(alias => ContainsTerm(lowered, alias)))
            .Select(item => item.Topic)
            .ToArray();
        RuleTopic? topic = topics.Length == 1 ? topics[0] : null;

        if (topic == RuleTopic.Initiative)
        {
            return SafeAnswer(
                normalized,
                rulesetId,
                rulesetId == "sr5"
                    ? "In SR5, act in descending order of Initiative Score. After a pass, reduce each score by 10. Anyone with a positive score gets another pass."
                    : "In SR6, roll initiative and resolve turns from highest to lowest. Your available Major and Minor Actions determine what you can do on your turn.",
                InitiativeCitations(rulesetId),
                "medium");
        }

        if (topic == RuleTopic.Edge)
        {
            return SafeAnswer(
                normalized,
                rulesetId,
                rulesetId == "sr5"
                    ? "In SR5, Edge is a scarce luck resource that lets you improve important rolls or rescue a bad situation. Treat it as a limited boost you save for high-impact moments."
                    : rulesetId == "sr6"
                        ? "In SR6, Edge is much more active and is meant to move in and out during play when positioning, gear, and circumstance matter. Think of it as the edition's momentum currency rather than a once-in-a-while panic button."
                        : "Edge exists in both editions, but SR5 uses it more like a limited luck reserve while SR6 expects it to flow more actively during play.",
                EdgeCitations(rulesetId),
                "medium");
        }

        if (topic == RuleTopic.Glitch)
        {
            if (rulesetId == "sr5")
            {
                // Reviewed against SR5DiceProvider.Evaluate. These are fixed
                // examples, never a calculation from opaque user prose.
                return SafeAnswer(
                    normalized,
                    rulesetId,
                    "In SR5, a glitch occurs when more than half the dice show 1. Exactly half does not trigger a glitch. "
                    + "A 5 or 6 counts as a hit. A glitch with zero hits is critical. "
                    + "For example, 1, 1, 1, 5 gives one hit and an ordinary glitch. "
                    + "Changing the 5 to a 4 makes it a critical glitch.",
                    [new RuleGhostCitation("Shadowrun Fifth Edition Core Rulebook", "Glitches, pp. 44–45",
                        "Check the number of ones first, then whether the roll had any hits.")],
                    "high");
            }

            return SafeAnswer(
                normalized,
                rulesetId,
                "A glitch is the game's sign that the attempt technically resolved but something went sideways. When it happens, keep the main outcome in view and add a complication, cost, or messy side effect instead of treating it as a separate rule universe.",
                CommonCoreCitations(rulesetId, "Core test resolution", "Glitches are best treated as messy success-or-failure complications, not as a total rules reset."),
                "medium");
        }

        if (topic == RuleTopic.Backlash)
        {
            return SafeAnswer(
                normalized,
                rulesetId,
                "Drain or Fade is the cost that pushes back after magical or resonance-heavy actions. Resolve the effect first, then handle the backlash with the edition's resistance procedure and apply the remaining consequence if the resistance is not enough.",
                CommonCoreCitations(rulesetId, "Magic and backlash", "Backlash is the balancing cost after the main effect resolves."),
                "medium");
        }

        if (topic == RuleTopic.Matrix)
        {
            return SafeAnswer(
                normalized,
                rulesetId,
                rulesetId == "auto"
                    ? "Matrix play changes enough between editions that you should tell me SR5 or SR6 before I summarize the sequence. Once you do, I can break down the loop into plain-language steps."
                    : "For Matrix questions, the safe shortcut is to think in three layers: what action you are attempting, what system resists it, and what long-tail risk or trace pressure you build by staying active too long. Tell me the exact Matrix action and I can summarize that path cleanly.",
                CommonCoreCitations(rulesetId, "Matrix action flow", "Matrix answers stay safer when we reduce them to action, resistance, and trace pressure."),
                rulesetId == "auto" ? "needs_edition" : "medium");
        }

        if (topic == RuleTopic.Damage)
        {
            return SafeAnswer(
                normalized,
                rulesetId,
                "Damage usually matters twice: once when you resist the incoming hit and again when accumulated injury starts dragging down later performance. Track the boxes cleanly, then apply the edition's penalty posture only after enough injury has piled up.",
                CommonCoreCitations(rulesetId, "Damage and wound pressure", "Damage changes both survival and later effectiveness."),
                "medium");
        }

        if (topic == RuleTopic.Gear)
        {
            return SafeAnswer(
                normalized,
                rulesetId,
                "Check whether your campaign allows the item at this stage, then check its Availability and legal status. Tell me the item and whether you are in creation or Career.",
                CommonCoreCitations(rulesetId, "Gear acquisition posture", "Acquisition is easier to summarize when the item and edition are explicit."),
                "medium");
        }

        return Clarify(
            rulesetId,
            "I can help, but I need the edition and the exact mechanic or action you want summarized.",
            [
                "Start with SR5 or SR6.",
                "Name the action, spell, Matrix move, or gear item.",
                "Tell me whether you want the short answer or a step-by-step summary."
            ]);
    }

    private RuleGhostResponse SafeAnswer(
        string question,
        string rulesetId,
        string answer,
        IReadOnlyList<RuleGhostCitation> citations,
        string confidence)
    {
        RuleSafeAnswerPacket packet = new(
            PacketId: $"rule-ghost-{Guid.NewGuid():N}",
            QuestionId: $"question-{Guid.NewGuid():N}",
            AccountScope: "anonymous",
            RulesetId: rulesetId,
            AnswerType: RulesCoachRouteTypes.RulesCalculationQuestion,
            Authority: "chummer6-rule-ghost",
            SafeSummary: answer,
            CalculationSteps: Array.Empty<RuleSafeCalculationStep>(),
            SourceAnchors: Array.Empty<RuleSafeSourceAnchor>(),
            ReceiptIds: citations.Select(static item => item.SourceLabel).ToArray(),
            Confidence: confidence,
            ForbiddenToAnswerly: ["sourcebook_text", "sourcebook_tables", "private_campaign_state", "secrets"],
            HumanizerInstruction: "Paraphrase the safe rules summary without reproducing book wording, pages, or tables.",
            FallbackMessage: "I can give a safe summary once you narrow the edition and mechanic.");
        RuleSafeOutputGateResult result = _humanizer.RenderReviewedSummary(packet);
        string safeAnswer = result.Allowed ? result.Output : packet.FallbackMessage;
        return new RuleGhostResponse(
            Answer: safeAnswer,
            Confidence: confidence,
            RulesetId: rulesetId,
            ClarificationNeeded: false,
            Refused: !result.Allowed,
            Citations: citations,
            SafeFollowUps:
            [
                "Which part of this rule is unclear?",
                "What action or item are you using?"
            ]);
    }

    private static RuleGhostResponse Clarify(string rulesetId, string answer, IReadOnlyList<string> followUps)
        => new(
            Answer: answer,
            Confidence: "needs_edition",
            RulesetId: rulesetId,
            ClarificationNeeded: true,
            Refused: false,
            Citations: Array.Empty<RuleGhostCitation>(),
            SafeFollowUps: followUps);

    private static RuleGhostResponse Refuse(string rulesetId, string answer, string label, string summary)
        => new(
            Answer: answer,
            Confidence: "policy_refusal",
            RulesetId: rulesetId,
            ClarificationNeeded: false,
            Refused: true,
            Citations: [new RuleGhostCitation(label, "Safe summary boundary", summary)],
            SafeFollowUps:
            [
                "Ask for a plain-language summary instead.",
                "Tell me the edition and the single mechanic you need."
            ]);

    private static IReadOnlyList<RuleGhostCitation> InitiativeCitations(string rulesetId)
        => rulesetId == "sr5"
            ? [
                new RuleGhostCitation("Shadowrun Fifth Edition Core Rulebook", "Initiative and action passes", "Your owned SR5 core book is the right anchor for pass-based initiative order."),
                new RuleGhostCitation("Shadowrun 5D - Grundregelwerk", "Initiative und Durchgaenge", "Your German SR5 core copy can be used as the same mechanical anchor.")
            ]
            : [
                new RuleGhostCitation("Shadowrun Sixth World", "Initiative and combat round flow", "Your owned SR6 core book is the right anchor for the flatter turn-order loop.")
            ];

    private static IReadOnlyList<RuleGhostCitation> EdgeCitations(string rulesetId)
        => rulesetId == "sr5"
            ? [
                new RuleGhostCitation("Shadowrun Fifth Edition Core Rulebook", "Edge attribute usage", "SR5 treats Edge as a limited high-impact luck resource.")
            ]
            : rulesetId == "sr6"
                ? [
                    new RuleGhostCitation("Shadowrun Sixth World", "Edge gain and spend loop", "SR6 expects Edge to move more actively during play.")
                ]
                : [
                    new RuleGhostCitation("Shadowrun Fifth Edition Core Rulebook", "Edge attribute usage", "SR5 uses Edge more sparingly."),
                    new RuleGhostCitation("Shadowrun Sixth World", "Edge gain and spend loop", "SR6 uses Edge more actively.")
                ];

    private static IReadOnlyList<RuleGhostCitation> CommonCoreCitations(string rulesetId, string sectionHint, string summary)
        => rulesetId == "sr6"
            ? [new RuleGhostCitation("Shadowrun Sixth World", sectionHint, summary)]
            : rulesetId == "sr5"
                ? [new RuleGhostCitation("Shadowrun Fifth Edition Core Rulebook", sectionHint, summary)]
                : [
                    new RuleGhostCitation("Shadowrun Fifth Edition Core Rulebook", sectionHint, summary),
                    new RuleGhostCitation("Shadowrun Sixth World", sectionHint, "The same topic exists in your SR6 core book, but the exact procedure may differ.")
                ];

    private static string ResolveRuleset(string? preferredRuleset, string loweredQuestion)
    {
        string normalized = (preferredRuleset ?? string.Empty).Trim().ToLowerInvariant();
        bool sr5 = Sr5Hints.Any(hint => ContainsTerm(loweredQuestion, hint));
        bool sr6 = Sr6Hints.Any(hint => ContainsTerm(loweredQuestion, hint));
        string preferred = Sr5Hints.Contains(normalized) ? "sr5"
            : Sr6Hints.Contains(normalized) ? "sr6"
            : "auto";

        if ((normalized.Length > 0 && normalized != "auto" && preferred == "auto")
            || (sr5 && sr6) || (sr5 && preferred == "sr6") || (sr6 && preferred == "sr5"))
        {
            return "auto";
        }

        return sr5 ? "sr5" : sr6 ? "sr6" : preferred;
    }

    private static bool ContainsTerm(string value, string term)
        => Regex.IsMatch(value, $@"\b{Regex.Escape(term)}\b", RegexOptions.CultureInvariant);

    private static string? NormalizeOptional(string? value, string parameterName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string normalized = value.Trim();
        if (normalized.Length > maxLength)
        {
            throw new ArgumentException(
                $"{parameterName} exceeds the maximum length of {maxLength} characters.",
                parameterName);
        }

        return normalized;
    }
}
