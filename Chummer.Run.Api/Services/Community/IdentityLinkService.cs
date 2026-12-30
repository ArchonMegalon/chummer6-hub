using Chummer.Run.Contracts.Community;
using Microsoft.Extensions.Configuration;

namespace Chummer.Run.Api.Services.Community;

public sealed class IdentityLinkService
{
    private const string DefaultOrchestratorBrain = "EA";
    private const string DefaultOfficialCompanionChannel = "telegram_official_bot";
    private const string DefaultWhatsappAiSupportPurpose = "ai_support_only";
    private const string DefaultWhatsappAiSupportOpeningPrompt =
        "Ask what questions the user has before giving product guidance.";
    private const string DefaultWhatsappAiSupportNote =
        "WhatsApp is stored only for support outreach. When support reaches out, it asks what questions the user has before helping. It is not used for account access, recovery, marketing, or public profile display.";
    private const string OrchestratorBrainConfigKey = "CHUMMER_IDENTITY_LINK_ORCHESTRATOR_BRAIN";
    private const string OfficialCompanionChannelConfigKey = "CHUMMER_IDENTITY_LINK_OFFICIAL_COMPANION_CHANNEL";
    private const string WhatsappSupportPurposeConfigKey = "CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_PURPOSE";
    private const string WhatsappSupportOpeningPromptConfigKey = "CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_OPENING_PROMPT";
    private const string WhatsappSupportNoteConfigKey = "CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_NOTE";

    private static readonly string[] SupportedIdentityProviders =
    {
        "email",
        "google",
        "facebook",
        "telegram"
    };

    private static readonly string[] SupportedChannels =
    {
        "telegram_official_bot",
        "whatsapp_official_business"
    };

    private static readonly string[] FutureCapabilities =
    {
        "telegram_user_bot",
        "facebook_login_optional",
        "provider_callbacks"
    };

    private readonly CommunityStore _store;
    private readonly AccountService _accounts;
    private readonly IConfiguration _configuration;
    private readonly IdentityLinkDefaults _defaults;

    public IdentityLinkService(CommunityStore store, AccountService accounts)
        : this(store, accounts, null)
    {
    }

    public IdentityLinkService(CommunityStore store, AccountService accounts, IConfiguration? configuration)
    {
        _store = store;
        _accounts = accounts;
        _configuration = configuration ?? new ConfigurationBuilder().Build();
        _defaults = ResolveDefaults(_configuration);
    }

    // Called only after fresh session introspection; cached profile email is not proof.
    internal (string UserId, string Email, string Name)? ResolveProductLiftMember(string subjectId, string? freshEmail)
    {
        var subject = AccountService.NormalizeOptional(subjectId);
        var email = AccountService.NormalizeOptional(freshEmail);
        if (subject is null || email is null || !IsExactEmail(email)) return null;

        using (_store.Enter())
        {
            if (!_store.UserIdBySubjectId.TryGetValue(subject, out var userId)
                || !_store.UsersById.TryGetValue(userId, out var user)
                || !Same(user.UserId, userId) || !Same(user.SubjectId, subject)
                || _store.UsersById.Values.Count(candidate => Same(candidate.SubjectId, subject)) != 1
                || _store.UserIdBySubjectId.Count(pair => Same(pair.Value, userId)) != 1)
                return null;
            _store.EnsureSubjectNotErasingLocked(subject);

            var proofs = _store.LinkedIdentities.Where(link => link.VerifiedAtUtc is not null
                && ((Same(link.Provider, "email") && Same(link.Status, "verified"))
                    || (Same(link.Provider, "google") && link.Status == "provider_backed"
                        && link.VerificationPolicy == "provider_backed")))
                .ToArray();
            var owned = proofs.Where(link => Same(link.UserId, userId)).ToArray();
            if (owned.Length == 0
                || owned.GroupBy(link => link.Provider, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1)
                || owned.Any(link => string.IsNullOrWhiteSpace(link.ProviderSubject)
                    || !IsExactEmail(ProofEmail(link)) || !Same(ProofEmail(link), email)))
                return null;

            // Reject both competing email ownership and a provider subject assigned twice,
            // including dangling links whose former account has been erased.
            if (_store.LinkedIdentities.Any(link => !Same(link.UserId, userId)
                && !Same(link.Status, "revoked")
                && (proofs.Contains(link) && Same(ProofEmail(link), email)
                    || owned.Any(proof => Same(proof.Provider, "google") && Same(proof.Provider, link.Provider)
                        && Same(proof.ProviderSubject, link.ProviderSubject)))))
                return null;

            var name = new[] { user.DisplayName, user.Handle }
                .Select(AccountService.NormalizeOptional)
                .FirstOrDefault(value => value is not null && !value.Contains('@')
                    && !value.Any(char.IsControl) && !Same(value, subject) && !Same(value, userId)
                    && !_store.LinkedIdentities.Any(link => Same(link.UserId, userId)
                        && Same(value, link.ProviderSubject))) ?? "Chummer member";
            return (userId, email.ToLowerInvariant(), name);
        }

        static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        static string? ProofEmail(LinkedIdentityDto link) => Same(link.Provider, "email")
            ? link.ProviderSubject : link.DisplayLabel;
        static bool IsExactEmail(string? value) => value is not null
            && System.Net.Mail.MailAddress.TryCreate(value, out var address)
            && string.Equals(address.Address, value, StringComparison.Ordinal)
            && value.Contains('@');
    }

    public AccountLinkSummaryDto GetSummary(string subjectId)
    {
        using (_store.Enter())
        {
            // Resolve the account and its links under one store lease so erasure cannot split them.
            var user = _accounts.EnsureUser(subjectId, subjectId);
            var identities = _store.LinkedIdentities
                .Where(link => string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(static link => link.IsPrimary)
                .ThenBy(static link => link.Provider, StringComparer.OrdinalIgnoreCase)
                .Select(RedactIdentityForSummary)
                .ToArray();
            var channels = _store.ChannelLinks
                .Where(link => string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(static link => link.ChannelKind, StringComparer.OrdinalIgnoreCase)
                .Select(RedactChannelForSummary)
                .ToArray();

            return new AccountLinkSummaryDto(
                user,
                identities,
                channels,
                RecommendedPrimaryAuth(identities),
                RecoveryPosture(identities),
                OrchestratorBrain: _defaults.OrchestratorBrain,
                OfficialCompanionChannel: _defaults.OfficialCompanionChannel,
                SupportedIdentityProviders,
                SupportedChannels,
                FutureCapabilities);
        }
    }

    public LinkedIdentityDto? FindLinkedIdentity(string provider, string providerSubject)
    {
        var normalizedProvider = NormalizeProvider(provider);
        var normalizedSubject = AccountService.NormalizeOptional(providerSubject);
        if (normalizedSubject is null)
        {
            return null;
        }

        using (_store.Enter())
        {
            return _store.LinkedIdentities.FirstOrDefault(link =>
                string.Equals(link.Provider, normalizedProvider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.ProviderSubject, normalizedSubject, StringComparison.OrdinalIgnoreCase)
                && IsOwnedIdentity(link));
        }
    }

    public LinkedIdentityDto? FindLinkedIdentityForUser(string userId, string provider)
    {
        var normalizedUserId = AccountService.NormalizeOptional(userId);
        if (normalizedUserId is null)
        {
            return null;
        }

        var normalizedProvider = NormalizeProvider(provider);
        using (_store.Enter())
        {
            return _store.LinkedIdentities.FirstOrDefault(link =>
                string.Equals(link.UserId, normalizedUserId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.Provider, normalizedProvider, StringComparison.OrdinalIgnoreCase)
                && IsOwnedIdentity(link));
        }
    }

    private static bool IsOwnedIdentity(LinkedIdentityDto link)
        => !string.Equals(link.Status, "revoked", StringComparison.OrdinalIgnoreCase)
            // Pending email requests must not reserve an address or hide its verified owner.
            && (!string.Equals(link.Provider, "email", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(link.Status, "verified", StringComparison.OrdinalIgnoreCase)
                    && link.VerifiedAtUtc is not null));

    internal HubUserEnsureResult AcceptVerifiedEmailSignIn(string subjectId, string? displayName, string email)
    {
        // The browser ticket already proved this address. Keep the owner check,
        // primary selection and confirmation in one synchronous store scope.
        using (_store.Enter())
        {
            var prior = FindLinkedIdentity("email", email);
            if (prior is not null && _accounts.GetById(prior.UserId)?.SubjectId != subjectId)
                throw new InvalidOperationException("This email belongs to another account.");
            var user = _accounts.EnsureUserWithStatus(subjectId, displayName, email);
            var link = LinkEmail(new(subjectId, email, MakePrimary: true));
            ConfirmIdentityLink(new(subjectId, link.IdentityLinkId));
            return user;
        }
    }

    internal bool IsCurrentRecoveryEmail(string subjectId, string email, string linkId)
    {
        using (_store.Enter())
        {
            var account = _accounts.GetBySubject(subjectId);
            return account is not null && ActiveEmail(account.UserId, email)?.IdentityLinkId == linkId;
        }
    }

    // Plan the protected callback before sending. Only persist after the mail
    // service accepts the request, and only if the observed account/link still exists.
    internal sealed record RecoveryStart(HubUserDto Account, string Email, LinkedIdentityDto? Previous, string LinkId);

    internal RecoveryStart PrepareRecoveryEmail(HubUserDto account, string email)
    {
        using (_store.Enter())
        {
            var previous = ActiveEmail(account.UserId, email);
            return new(account, email, previous, previous is not null && IsOwnedIdentity(previous)
                ? previous.IdentityLinkId : AccountService.NewId("idl"));
        }
    }

    private LinkedIdentityDto? ActiveEmail(string userId, string email)
        => _store.LinkedIdentities.FirstOrDefault(link =>
            string.Equals(link.UserId, userId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(link.Provider, "email", StringComparison.OrdinalIgnoreCase)
            && string.Equals(link.ProviderSubject, email, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(link.Status, "revoked", StringComparison.OrdinalIgnoreCase));

    internal LinkedIdentityDto RecordRecoveryEmail(RecoveryStart start)
    {
        using (_store.Enter())
        {
            var current = _accounts.GetBySubject(start.Account.SubjectId);
            if (current is null || current.UserId != start.Account.UserId
                || current.CreatedAtUtc != start.Account.CreatedAtUtc
                || current.AccountIncarnationId != start.Account.AccountIncarnationId
                || ActiveEmail(current.UserId, start.Email) != start.Previous
                || (FindLinkedIdentity("email", start.Email) is { } owner && owner.UserId != current.UserId))
                throw new InvalidOperationException("The account or email changed. Start verification again.");
            if (start.Previous is { } existing && IsOwnedIdentity(existing))
                return existing;

            return LinkEmail(new(current.SubjectId, start.Email, MakePrimary: false), start.LinkId);
        }
    }

    public LinkedIdentityDto LinkEmail(LinkEmailIdentityRequest request) => LinkEmail(request, null);

    private LinkedIdentityDto LinkEmail(LinkEmailIdentityRequest request, string? pendingId)
    {
        var subjectId = AccountService.NormalizeRequired(request.SubjectId, nameof(request.SubjectId));
        var email = AccountService.NormalizeRequired(request.Email, nameof(request.Email)).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        using (_store.Enter())
        {
            var user = _accounts.EnsureUser(subjectId, subjectId);
            var active = ActiveEmail(user.UserId, email);
            var existingIndex = active is null ? -1 : _store.LinkedIdentities.IndexOf(active);

            if (existingIndex >= 0)
            {
                var existing = _store.LinkedIdentities[existingIndex];
                if (request.MakePrimary)
                {
                    DemotePrimaryAuthLocked(user.UserId);
                }

                var updated = existing with
                {
                    IdentityLinkId = pendingId ?? existing.IdentityLinkId,
                    DisplayLabel = email,
                    IsPrimary = request.MakePrimary || existing.IsPrimary,
                    UpdatedAtUtc = now,
                    Note = "Email verification is pending until the transactional mail callback confirms the link."
                };
                _store.LinkedIdentities[existingIndex] = updated;
                _store.PersistLocked();
                return updated;
            }

            if (request.MakePrimary)
            {
                DemotePrimaryAuthLocked(user.UserId);
            }

            var created = new LinkedIdentityDto(
                IdentityLinkId: pendingId ?? AccountService.NewId("idl"),
                UserId: user.UserId,
                Provider: "email",
                LinkKind: "password_or_magic_link",
                ProviderSubject: email,
                DisplayLabel: email,
                Status: "pending_verification",
                VerificationPolicy: "required",
                IsPrimary: request.MakePrimary,
                CreatedAtUtc: now,
                UpdatedAtUtc: now,
                VerifiedAtUtc: null,
                Note: "Email verification is pending until the transactional mail callback confirms the link.");
            _store.LinkedIdentities.Add(created);
            _store.PersistLocked();
            return created;
        }
    }

    public LinkedIdentityDto ConfirmIdentityLink(ConfirmIdentityLinkRequest request)
    {
        var subjectId = AccountService.NormalizeRequired(request.SubjectId, nameof(request.SubjectId));
        var identityLinkId = AccountService.NormalizeRequired(request.IdentityLinkId, nameof(request.IdentityLinkId));
        var now = DateTimeOffset.UtcNow;

        using (_store.Enter())
        {
            _store.EnsureSubjectNotErasingLocked(subjectId);
            // Confirmation requires an existing account. Ensuring it here could
            // persist profile changes before the identity write succeeds.
            var user = _accounts.GetBySubject(subjectId)
                ?? throw new KeyNotFoundException($"Unknown identity link: {identityLinkId}");
            var index = _store.LinkedIdentities.FindIndex(link =>
                string.Equals(link.IdentityLinkId, identityLinkId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new KeyNotFoundException($"Unknown identity link: {identityLinkId}");
            }

            var existing = _store.LinkedIdentities[index];
            if (string.Equals(existing.Status, "revoked", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("This identity link has been revoked. Start a new verification.");
            }

            if (string.Equals(existing.Provider, "email", StringComparison.OrdinalIgnoreCase)
                && _store.LinkedIdentities.Any(link =>
                    string.Equals(link.Provider, "email", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(link.ProviderSubject, existing.ProviderSubject, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase)
                    && IsOwnedIdentity(link)))
            {
                // Recheck under the mutation lock: another pending request may have won verification.
                throw new InvalidOperationException("This email is already linked to another Chummer account.");
            }

            var updated = existing with
            {
                Status = existing.Provider.Equals("email", StringComparison.OrdinalIgnoreCase)
                    ? "verified"
                    : "provider_backed",
                VerificationPolicy = existing.Provider.Equals("email", StringComparison.OrdinalIgnoreCase)
                    ? "required"
                    : "provider_backed",
                VerifiedAtUtc = now,
                UpdatedAtUtc = now,
                Note = existing.Provider.Equals("email", StringComparison.OrdinalIgnoreCase)
                    ? "Email link confirmed."
                    : "Provider-backed identity link confirmed."
            };
            _store.LinkedIdentities[index] = updated;
            try
            {
                _store.PersistLocked();
            }
            catch
            {
                // Restore memory only. An uncertain primary commit keeps the
                // store poisoned until a fresh instance reconciles its head.
                _store.LinkedIdentities[index] = existing;
                throw;
            }
            return updated;
        }
    }

    public LinkedIdentityDto ConfirmEmailLink(string subjectId, string email, string identityLinkId)
    {
        var normalizedSubjectId = AccountService.NormalizeRequired(subjectId, nameof(subjectId));
        var normalizedEmail = AccountService.NormalizeRequired(email, nameof(email));
        using (_store.Enter())
        {
            var user = _accounts.GetBySubject(normalizedSubjectId);
            var link = _store.LinkedIdentities.FirstOrDefault(link =>
                user is not null && string.Equals(link.IdentityLinkId, identityLinkId, StringComparison.Ordinal)
                && string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.Provider, "email", StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.ProviderSubject, normalizedEmail, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(link.Status, "revoked", StringComparison.OrdinalIgnoreCase));
            if (link is null)
            {
                throw new InvalidOperationException("No active email verification request matches this account and address.");
            }

            // A recovery callback confirms its existing request; it cannot recreate a revoked link.
            return ConfirmIdentityLink(new ConfirmIdentityLinkRequest(normalizedSubjectId, link.IdentityLinkId));
        }
    }

    public LinkedIdentityDto LinkExternalIdentity(LinkExternalIdentityRequest request)
    {
        var subjectId = AccountService.NormalizeRequired(request.SubjectId, nameof(request.SubjectId));
        var provider = NormalizeProvider(request.Provider);
        var providerSubject = AccountService.NormalizeRequired(request.ProviderSubject, nameof(request.ProviderSubject));
        var now = DateTimeOffset.UtcNow;
        var linkKind = ResolveExternalIdentityLinkKind(provider);
        var status = ResolveExternalIdentityStatus(provider);
        var verificationPolicy = ResolveExternalIdentityVerificationPolicy(provider);
        var displayLabel = AccountService.NormalizeOptional(request.DisplayLabel) ?? providerSubject;
        var note = ResolveExternalIdentityNote(provider);

        using (_store.Enter())
        {
            var user = _accounts.EnsureUser(subjectId, subjectId);
            var conflictingIndex = _store.LinkedIdentities.FindIndex(link =>
                string.Equals(link.Provider, provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.ProviderSubject, providerSubject, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(link.Status, "revoked", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase));
            var orphanedConflictIndex = -1;
            if (conflictingIndex >= 0)
            {
                var conflicting = _store.LinkedIdentities[conflictingIndex];
                if (_accounts.GetById(conflicting.UserId) is not null)
                {
                    throw new InvalidOperationException($"This {provider} identity is already linked to another Chummer account.");
                }

                orphanedConflictIndex = conflictingIndex;
            }

            var existingIndex = _store.LinkedIdentities.FindIndex(link =>
                string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.Provider, provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.ProviderSubject, providerSubject, StringComparison.OrdinalIgnoreCase));
            bool needsPrimaryPromotion = request.MakePrimary
                && (existingIndex < 0 || !_store.LinkedIdentities[existingIndex].IsPrimary);
            if (needsPrimaryPromotion)
            {
                DemotePrimaryAuthLocked(user.UserId);
            }

            if (existingIndex >= 0)
            {
                var existing = _store.LinkedIdentities[existingIndex];
                bool resolvedPrimary = request.MakePrimary || existing.IsPrimary;
                DateTimeOffset? resolvedVerifiedAtUtc = existing.VerifiedAtUtc ?? now;
                if (string.Equals(existing.DisplayLabel, displayLabel, StringComparison.Ordinal)
                    && string.Equals(existing.Status, status, StringComparison.Ordinal)
                    && string.Equals(existing.VerificationPolicy, verificationPolicy, StringComparison.Ordinal)
                    && existing.IsPrimary == resolvedPrimary
                    && existing.VerifiedAtUtc == resolvedVerifiedAtUtc
                    && string.Equals(existing.Note, note, StringComparison.Ordinal))
                {
                    return existing;
                }

                var updated = existing with
                {
                    DisplayLabel = displayLabel,
                    Status = status,
                    VerificationPolicy = verificationPolicy,
                    IsPrimary = resolvedPrimary,
                    UpdatedAtUtc = now,
                    VerifiedAtUtc = resolvedVerifiedAtUtc,
                    Note = note
                };
                _store.LinkedIdentities[existingIndex] = updated;
                _store.PersistLocked();
                return updated;
            }

            if (orphanedConflictIndex >= 0)
            {
                var orphaned = _store.LinkedIdentities[orphanedConflictIndex];
                var repaired = orphaned with
                {
                    UserId = user.UserId,
                    LinkKind = linkKind,
                    DisplayLabel = displayLabel,
                    Status = status,
                    VerificationPolicy = verificationPolicy,
                    IsPrimary = request.MakePrimary,
                    UpdatedAtUtc = now,
                    VerifiedAtUtc = orphaned.VerifiedAtUtc ?? now,
                    Note = note
                };
                _store.LinkedIdentities[orphanedConflictIndex] = repaired;
                _store.PersistLocked();
                return repaired;
            }

            var created = new LinkedIdentityDto(
                IdentityLinkId: AccountService.NewId("idl"),
                UserId: user.UserId,
                Provider: provider,
                LinkKind: linkKind,
                ProviderSubject: providerSubject,
                DisplayLabel: displayLabel,
                Status: status,
                VerificationPolicy: verificationPolicy,
                IsPrimary: request.MakePrimary,
                CreatedAtUtc: now,
                UpdatedAtUtc: now,
                VerifiedAtUtc: now,
                Note: note);
            _store.LinkedIdentities.Add(created);
            _store.PersistLocked();
            return created;
        }
    }

    private static string ResolveExternalIdentityLinkKind(string provider)
        => provider == "telegram" ? "linked_identity" : "social_auth";

    private static string ResolveExternalIdentityStatus(string provider)
        => provider == "telegram" ? "linked" : "provider_backed";

    private static string ResolveExternalIdentityVerificationPolicy(string provider)
        => provider == "telegram" ? "channel_identity" : "provider_backed";

    private static string? ResolveExternalIdentityNote(string provider)
        => provider switch
        {
            "google" => "Google is the preferred mainstream social bootstrap for Hub onboarding.",
            "facebook" => "Facebook remains optional and should stay demand-driven rather than default.",
            "telegram" => "Telegram identity linking is separate from channel/bot routing.",
            _ => null
        };

    public ChannelLinkDto LinkChannel(LinkChannelRequest request)
    {
        var subjectId = AccountService.NormalizeRequired(request.SubjectId, nameof(request.SubjectId));
        var channelKind = NormalizeChannelKind(request.ChannelKind);
        var channelHandle = AccountService.NormalizeOptional(request.ChannelHandle) ?? channelKind;
        var normalizedHandle = NormalizeRequiredChannelHandle(channelKind, channelHandle);
        var now = DateTimeOffset.UtcNow;

        using (_store.Enter())
        {
            var user = _accounts.EnsureUser(subjectId, subjectId);
            var existingIndex = _store.ChannelLinks.FindIndex(link =>
                string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.ChannelKind, channelKind, StringComparison.OrdinalIgnoreCase));

            var status = channelKind switch
            {
                "telegram_official_bot" => "pending_verification",
                "whatsapp_official_business" => "linked",
                "telegram_user_bot" => "future_capability",
                _ => "linked"
            };
            var note = channelKind switch
            {
                "telegram_official_bot" => "Telegram companion linking stays pending until the official bot confirms the account handshake.",
                "whatsapp_official_business" => _defaults.WhatsappSupportNote,
                "telegram_user_bot" => "Bring-your-own Telegram bots are intentionally deferred until ownership, verification, and policy controls are stronger.",
                _ => null
            };
            var official = channelKind is "telegram_official_bot" or "whatsapp_official_business";
            var purpose = ResolveChannelPurpose(channelKind, request.Purpose);
            var aiSupportOpeningPrompt = ResolveAiSupportOpeningPrompt(channelKind, request.AiSupportOpeningPrompt);

            if (existingIndex >= 0)
            {
                var updated = _store.ChannelLinks[existingIndex] with
                {
                    DisplayLabel = normalizedHandle,
                    Status = status,
                    NotificationsEnabled = request.NotificationsEnabled,
                    UpdatedAtUtc = now,
                    Note = note,
                    Purpose = purpose,
                    AiSupportOpeningPrompt = aiSupportOpeningPrompt
                };
                _store.ChannelLinks[existingIndex] = updated;
                _store.PersistLocked();
                return updated;
            }

            var created = new ChannelLinkDto(
                ChannelLinkId: AccountService.NewId("chn"),
                UserId: user.UserId,
                ChannelKind: channelKind,
                DisplayLabel: normalizedHandle,
                Status: status,
                OfficialChannel: official,
                NotificationsEnabled: request.NotificationsEnabled,
                CreatedAtUtc: now,
                UpdatedAtUtc: now,
                Note: note)
            {
                Purpose = purpose,
                AiSupportOpeningPrompt = aiSupportOpeningPrompt
            };
            _store.ChannelLinks.Add(created);
            _store.PersistLocked();
            return created;
        }
    }

    public ChannelLinkDto LinkChannelToExecutiveAssistant(string channelKind, LinkChannelToExecutiveAssistantRequest request)
    {
        var subjectId = AccountService.NormalizeRequired(request.SubjectId, nameof(request.SubjectId));
        var normalizedChannelKind = NormalizeChannelKind(channelKind);
        var requestedChannelHandle = NormalizeOptionalChannelHandle(
            normalizedChannelKind,
            AccountService.NormalizeOptional(request.ChannelHandle));
        var now = DateTimeOffset.UtcNow;
        var purpose = ResolveChannelPurpose(normalizedChannelKind, request.Purpose);
        var aiSupportOpeningPrompt = ResolveAiSupportOpeningPrompt(normalizedChannelKind, request.AiSupportOpeningPrompt);
        var note = normalizedChannelKind == "whatsapp_official_business"
            ? _defaults.WhatsappSupportNote
            : "Channel is now linked.";

        using (_store.Enter())
        {
            var user = _accounts.EnsureUser(subjectId, subjectId);
            var existingIndex = _store.ChannelLinks.FindIndex(link =>
                string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.ChannelKind, normalizedChannelKind, StringComparison.OrdinalIgnoreCase));

            if (existingIndex < 0)
            {
                if (requestedChannelHandle is null)
                {
                    throw new InvalidOperationException(
                        $"No existing {normalizedChannelKind} channel is linked for this account. Save a channel handle first or send it in the request.");
                }

                var created = new ChannelLinkDto(
                    ChannelLinkId: AccountService.NewId("chn"),
                    UserId: user.UserId,
                    ChannelKind: normalizedChannelKind,
                    DisplayLabel: requestedChannelHandle,
                    Status: "ea_linked",
                    OfficialChannel: normalizedChannelKind is "telegram_official_bot" or "whatsapp_official_business",
                    NotificationsEnabled: ResolveChannelNotificationsEnabled(normalizedChannelKind, request.NotificationsEnabled, existing: null),
                    CreatedAtUtc: now,
                    UpdatedAtUtc: now,
                    Note: note)
                {
                    Purpose = purpose,
                    AiSupportOpeningPrompt = aiSupportOpeningPrompt
                };

                _store.ChannelLinks.Add(created);
                _store.PersistLocked();
                return created;
            }

            var existing = _store.ChannelLinks[existingIndex];
            var displayLabel = requestedChannelHandle
                ?? NormalizeOptionalChannelHandle(normalizedChannelKind, existing.DisplayLabel)
                ?? existing.DisplayLabel;

            var updated = existing with
            {
                DisplayLabel = displayLabel,
                Status = "ea_linked",
                NotificationsEnabled = ResolveChannelNotificationsEnabled(normalizedChannelKind, request.NotificationsEnabled, existing.NotificationsEnabled),
                UpdatedAtUtc = now,
                Note = note,
                Purpose = purpose,
                AiSupportOpeningPrompt = aiSupportOpeningPrompt
            };

            _store.ChannelLinks[existingIndex] = updated;
            _store.PersistLocked();
            return updated;
        }
    }

    public ChannelDeepLinkResponse GetChannelDeepLink(string subjectId, string channelKind, string? channelHandle)
    {
        var normalizedSubjectId = AccountService.NormalizeRequired(subjectId, nameof(subjectId));
        var normalizedChannelKind = NormalizeChannelKind(channelKind);

        string? resolvedHandle;
        using (_store.Enter())
        {
            var user = _accounts.EnsureUser(normalizedSubjectId, normalizedSubjectId);
            var stored = _store.ChannelLinks.FirstOrDefault(link =>
                string.Equals(link.UserId, user.UserId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.ChannelKind, normalizedChannelKind, StringComparison.OrdinalIgnoreCase));

            resolvedHandle = AccountService.NormalizeOptional(channelHandle) ?? stored?.DisplayLabel;
        }

        if (resolvedHandle is null)
        {
            throw new ArgumentException($"A channel handle is required for {normalizedChannelKind}.");
        }

        var normalizedHandle = NormalizeOptionalChannelHandle(normalizedChannelKind, resolvedHandle)
            ?? throw new ArgumentException($"A valid channel handle is required for {normalizedChannelKind}.");

        var (normalizedChannelHandle, deepLink, alternateDeepLink) = BuildChannelDeepLink(normalizedChannelKind, normalizedHandle);

        return new ChannelDeepLinkResponse(
            ChannelKind: normalizedChannelKind,
            ChannelHandle: normalizedChannelHandle,
            DeepLink: deepLink,
            QrImageUrl: BuildQrImageUrl(deepLink),
            AlternateDeepLink: alternateDeepLink);
    }

    private static LinkedIdentityDto RedactIdentityForSummary(LinkedIdentityDto link)
        => link with
        {
            ProviderSubject = string.Equals(link.Provider, "email", StringComparison.OrdinalIgnoreCase)
                ? link.DisplayLabel
                : "hidden",
            Note = null,
        };

    private static ChannelLinkDto RedactChannelForSummary(ChannelLinkDto link)
        => link with
        {
            Note = null,
        };

    private static string NormalizeConfiguredValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static IdentityLinkDefaults ResolveDefaults(IConfiguration configuration)
        => new(
            OrchestratorBrain: NormalizeConfiguredValue(configuration[OrchestratorBrainConfigKey]).Length > 0
                ? NormalizeConfiguredValue(configuration[OrchestratorBrainConfigKey])
                : DefaultOrchestratorBrain,
            OfficialCompanionChannel: NormalizeConfiguredValue(configuration[OfficialCompanionChannelConfigKey]).Length > 0
                ? NormalizeConfiguredValue(configuration[OfficialCompanionChannelConfigKey])
                : DefaultOfficialCompanionChannel,
            WhatsappSupportPurpose: NormalizeConfiguredValue(configuration[WhatsappSupportPurposeConfigKey]).Length > 0
                ? NormalizeConfiguredValue(configuration[WhatsappSupportPurposeConfigKey])
                : DefaultWhatsappAiSupportPurpose,
            WhatsappSupportOpeningPrompt: NormalizeConfiguredValue(configuration[WhatsappSupportOpeningPromptConfigKey]).Length > 0
                ? NormalizeConfiguredValue(configuration[WhatsappSupportOpeningPromptConfigKey])
                : DefaultWhatsappAiSupportOpeningPrompt,
            WhatsappSupportNote: NormalizeConfiguredValue(configuration[WhatsappSupportNoteConfigKey]).Length > 0
                ? NormalizeConfiguredValue(configuration[WhatsappSupportNoteConfigKey])
                : DefaultWhatsappAiSupportNote);

    private string ResolveChannelPurpose(string channelKind, string? requestedPurpose)
    {
        if (string.Equals(channelKind, "whatsapp_official_business", StringComparison.OrdinalIgnoreCase))
        {
            string requested = NormalizeConfiguredValue(requestedPurpose);
            return requested.Length > 0
                ? requested
                : _defaults.WhatsappSupportPurpose;
        }

        return AccountService.NormalizeOptional(requestedPurpose) ?? string.Empty;
    }

    private string ResolveAiSupportOpeningPrompt(string channelKind, string? requestedPrompt)
    {
        if (string.Equals(channelKind, "whatsapp_official_business", StringComparison.OrdinalIgnoreCase))
        {
            string requested = NormalizeConfiguredValue(requestedPrompt);
            return requested.Length > 0
                ? requested
                : _defaults.WhatsappSupportOpeningPrompt;
        }

        return AccountService.NormalizeOptional(requestedPrompt) ?? string.Empty;
    }

    private static bool ResolveChannelNotificationsEnabled(string channelKind, bool? requested, bool? existing)
    {
        if (requested.HasValue)
        {
            return requested.Value;
        }

        if (existing.HasValue)
        {
            return existing.Value;
        }

        return !string.Equals(channelKind, "whatsapp_official_business", StringComparison.OrdinalIgnoreCase);
    }

    private void DemotePrimaryAuthLocked(string userId)
    {
        for (var i = 0; i < _store.LinkedIdentities.Count; i++)
        {
            var existing = _store.LinkedIdentities[i];
            if (!string.Equals(existing.UserId, userId, StringComparison.OrdinalIgnoreCase) || !existing.IsPrimary)
            {
                continue;
            }

            _store.LinkedIdentities[i] = existing with
            {
                IsPrimary = false,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
        }
    }

    private static string RecommendedPrimaryAuth(IReadOnlyList<LinkedIdentityDto> identities)
    {
        var primary = identities.FirstOrDefault(static link => link.IsPrimary && link.Status != "revoked");
        if (primary is not null)
        {
            return primary.Provider;
        }

        if (identities.Any(static link => link.Provider == "google" && link.Status == "provider_backed"))
        {
            return "google";
        }

        if (identities.Any(static link => link.Provider == "email" && (link.Status == "verified" || link.Status == "pending_verification")))
        {
            return "email";
        }

        return "email";
    }

    private static string RecoveryPosture(IReadOnlyList<LinkedIdentityDto> identities)
    {
        if (identities.Any(static link => link.Provider == "email" && link.Status == "verified"))
        {
            return "verified_email";
        }

        if (identities.Any(static link => (link.Provider == "google" || link.Provider == "facebook") && link.Status == "provider_backed"))
        {
            return "provider_backed";
        }

        if (identities.Any(static link => link.Provider == "email" && link.Status == "pending_verification"))
        {
            return "awaiting_email_verification";
        }

        return "recovery_unset";
    }

    private static (string NormalizedHandle, string DeepLink, string? AlternateDeepLink) BuildChannelDeepLink(string channelKind, string rawHandle)
    {
        return channelKind switch
        {
            "telegram_official_bot" => BuildTelegramDeepLink(rawHandle),
            "whatsapp_official_business" => BuildWhatsappDeepLink(rawHandle),
            "telegram_user_bot" => BuildTelegramDeepLink(rawHandle),
            _ => throw new ArgumentException($"Unsupported channel kind '{channelKind}'.")
        };
    }

    private static string BuildQrImageUrl(string deepLink)
        => $"https://api.qrserver.com/v1/create-qr-code/?size=640x640&margin=16&data={Uri.EscapeDataString(deepLink)}";

    private static (string NormalizedHandle, string DeepLink, string? AlternateDeepLink) BuildTelegramDeepLink(string rawHandle)
    {
        var normalizedHandle = NormalizeTelegramHandle(rawHandle);
        var deepLink = $"https://t.me/{Uri.EscapeDataString(normalizedHandle)}";
        return (normalizedHandle, deepLink, $"https://telegram.me/{Uri.EscapeDataString(normalizedHandle)}");
    }

    private static (string NormalizedHandle, string DeepLink, string? AlternateDeepLink) BuildWhatsappDeepLink(string rawHandle)
    {
        string digits = NormalizeWhatsappHandle(rawHandle);
        return (digits, $"https://wa.me/{digits}", $"whatsapp://send?phone={digits}");
    }

    private static string NormalizeWhatsappHandle(string rawHandle)
    {
        var digits = new string(rawHandle.Where(char.IsDigit).ToArray());
        if (digits.Length < 7)
        {
            throw new ArgumentException("WhatsApp number must include country code and at least 7 digits.");
        }

        return digits;
    }

    private static string NormalizeChannelHandleForDisplay(string channelKind, string rawHandle)
        => channelKind switch
        {
            "whatsapp_official_business" => NormalizeWhatsappHandle(rawHandle),
            "telegram_official_bot" => NormalizeTelegramHandle(rawHandle),
            "telegram_user_bot" => NormalizeTelegramHandle(rawHandle),
            _ => rawHandle.Trim()
        };

    private static string? NormalizeOptionalChannelHandle(string channelKind, string? rawHandle)
        => string.IsNullOrWhiteSpace(rawHandle)
            ? null
            : NormalizeChannelHandleForDisplay(channelKind, rawHandle);

    private static string NormalizeRequiredChannelHandle(string channelKind, string rawHandle)
        => NormalizeOptionalChannelHandle(channelKind, rawHandle)
           ?? throw new ArgumentException("Channel handle is required.");

    private static string NormalizeTelegramHandle(string rawHandle)
    {
        string trimmed = rawHandle.Trim();
        if (trimmed.StartsWith("@", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[1..];
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            && uri.Host.StartsWith("t.me", StringComparison.OrdinalIgnoreCase))
        {
            string path = uri.AbsolutePath.Trim('/');
            if (!string.IsNullOrWhiteSpace(path))
            {
                return path.Split('/', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            }

            string queryHandle = TryReadQueryParameter(uri.Query, "start") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(queryHandle))
            {
                return queryHandle.TrimStart('@');
            }
        }

        if (trimmed.StartsWith("tg://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? deepLinkUri))
        {
            string domain = deepLinkUri.Host;
            if (!string.IsNullOrWhiteSpace(domain) && !string.Equals(domain, "resolve", StringComparison.OrdinalIgnoreCase))
            {
                return domain;
            }

            string queryDomain = TryReadQueryParameter(deepLinkUri.Query, "domain") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(queryDomain))
            {
                return queryDomain.TrimStart('@');
            }
        }

        if (trimmed.Contains(' ') )
        {
            trimmed = trimmed.Replace(" ", string.Empty);
        }

        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Telegram handle cannot be empty.");
        }

        return trimmed;
    }

    private static string? TryReadQueryParameter(string query, string key)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var normalizedKey = key.Trim().ToLowerInvariant();
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            string candidateKey = Uri.UnescapeDataString(pair[..separator]).ToLowerInvariant();
            if (!string.Equals(candidateKey, normalizedKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return Uri.UnescapeDataString(pair[(separator + 1)..]);
        }

        return null;
    }

    private static string NormalizeProvider(string value)
    {
        var provider = AccountService.NormalizeRequired(value, nameof(value)).ToLowerInvariant();
        if (!SupportedIdentityProviders.Contains(provider, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unsupported identity provider '{provider}'.");
        }

        return provider;
    }

    private static string NormalizeChannelKind(string value)
    {
        var normalized = AccountService.NormalizeRequired(value, nameof(value)).ToLowerInvariant();
        return normalized switch
        {
            "telegram_official_bot" => normalized,
            "telegram_user_bot" => normalized,
            "whatsapp_official_business" => normalized,
            _ => throw new ArgumentException($"Unsupported channel kind '{normalized}'.")
        };
    }

    private sealed record IdentityLinkDefaults(
        string OrchestratorBrain,
        string OfficialCompanionChannel,
        string WhatsappSupportPurpose,
        string WhatsappSupportOpeningPrompt,
        string WhatsappSupportNote);
}
