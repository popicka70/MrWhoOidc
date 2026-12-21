using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.Users;
using MrWhoOidc.Auth.Utils;
using MrWhoOidc.WebAuth.Services;
using MrWhoOidc.WebAuth.Observability;

namespace MrWhoOidc.WebAuth.Handlers.External;

/// <summary>
/// Result of user provisioning/linking operation.
/// </summary>
public sealed class UserProvisioningResult
{
    public bool Success { get; init; }
    public Guid? UserId { get; init; }
    public string? Outcome { get; init; }
    public bool RequiresConfirmation { get; init; }
    public ConfirmModel? ConfirmationModel { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Handles user provisioning and linking for external OIDC identities.
/// </summary>
public interface IExternalOidcUserProvisioner
{
    Task<UserProvisioningResult> ProvisionOrLinkUserAsync(
        string provider,
        string issuer,
        string subject,
        string? email,
        string? name,
        string? returnUrl,
        string? clientId,
        string? correlationId,
        string? correlationHandle,
        IReadOnlyDictionary<string, string> mappedClaims,
        bool isLinking = false,
        Guid? targetUserId = null,
        bool isPlatformLogin = false,
        CancellationToken cancellationToken = default);
}

internal sealed class ExternalOidcUserProvisioner : IExternalOidcUserProvisioner
{
    private readonly AuthDbContext _db;
    private readonly ILogger<ExternalOidcUserProvisioner> _logger;
    private readonly IRegistrationWorkflowService _registrationService;
    private readonly IEmailConfirmationWorkflow _emailWorkflow;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly IUserAccountProvisioner _accountProvisioner;
    private readonly IClientStore _clientStore;
    private readonly IAuditSink _audit;
    private readonly ITenantDomainClaimService _tenantDomainClaims;

    public ExternalOidcUserProvisioner(
        AuthDbContext db,
        ILogger<ExternalOidcUserProvisioner> logger,
        IRegistrationWorkflowService registrationService,
        IEmailConfirmationWorkflow emailWorkflow,
        ITenantAccessor tenantAccessor,
        IUserAccountProvisioner accountProvisioner,
        IClientStore clientStore,
        IAuditSink audit,
        ITenantDomainClaimService tenantDomainClaims)
    {
        _db = db;
        _logger = logger;
        _registrationService = registrationService;
        _emailWorkflow = emailWorkflow;
        _tenantAccessor = tenantAccessor;
        _accountProvisioner = accountProvisioner;
        _clientStore = clientStore;
        _audit = audit;
        _tenantDomainClaims = tenantDomainClaims;
    }

    public async Task<UserProvisioningResult> ProvisionOrLinkUserAsync(
        string provider,
        string issuer,
        string subject,
        string? email,
        string? name,
        string? returnUrl,
        string? clientId,
        string? correlationId,
        string? correlationHandle,
        IReadOnlyDictionary<string, string> mappedClaims,
        bool isLinking = false,
        Guid? targetUserId = null,
        bool isPlatformLogin = false,
        CancellationToken cancellationToken = default)
    {
        var ext = await _db.ExternalIdentities
            .FirstOrDefaultAsync(x => x.Issuer == issuer && x.Subject == subject, cancellationToken);

        var userEmail = mappedClaims.TryGetValue("email", out var me) ? me : email;
        var userName = mappedClaims.TryGetValue("name", out var mn) ? mn : name;
        var emailVerifiedByProvider = IsEmailVerifiedByProvider(mappedClaims);

        // Prefer the validated clientId from the external state (captured at flow start).
        // Fall back to returnUrl parsing only when needed, and always validate via the client store.
        var clientPublicId = !string.IsNullOrWhiteSpace(clientId)
            ? clientId
            : ExternalOidcUrlHelpers.TryGetClientIdFromReturnUrl(returnUrl);

        var clientEntity = string.IsNullOrWhiteSpace(clientPublicId)
            ? null
            : await _clientStore.FindByClientIdAsync(clientPublicId, cancellationToken);

        // Enforce tenant boundaries when a tenant context exists.
        if (clientEntity is not null && _tenantAccessor.CurrentTenant is { TenantId: var currentTenantId } && clientEntity.TenantId != currentTenantId)
        {
            clientEntity = null;
        }

        var allowAutoProvision = clientEntity?.AllowExternalAutoProvision ?? true;
        var allowEmailLinking = clientEntity?.AllowExternalEmailLinking ?? true;

        // When a client opts into auto-approval for external IdP logins, we treat successful external sign-in
        // as sufficient to ensure a client assignment exists (backfills previously-created users).
        var autoApprovalMode = clientEntity?.AutoApprovalMode ?? AutoApprovalMode.No;
        var shouldEnsureClientAssignment = clientEntity is not null &&
            (autoApprovalMode == AutoApprovalMode.All || autoApprovalMode == AutoApprovalMode.OnlyExternalIdp);

        if (isLinking && targetUserId.HasValue)
        {
            if (ext is not null && ext.UserId != targetUserId.Value)
            {
                return new UserProvisioningResult
                {
                    Success = false,
                    ErrorCode = "account_already_linked",
                    ErrorMessage = "This external account is already linked to another user."
                };
            }

            if (ext is null)
            {
                var newExt = new ExternalIdentity
                {
                    Issuer = issuer,
                    Subject = subject,
                    UserId = targetUserId.Value,
                    ProviderName = provider,
                    ClaimsJson = BuildClaimsJson(email, name),
                    CreatedAt = DateTimeOffset.UtcNow,
                    LastSeenAt = DateTimeOffset.UtcNow
                };
                _db.ExternalIdentities.Add(newExt);
                await _db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                ext.LastSeenAt = DateTimeOffset.UtcNow;
                ext.ClaimsJson = BuildClaimsJson(email, name);
                await _db.SaveChangesAsync(cancellationToken);
            }

            return new UserProvisioningResult
            {
                Success = true,
                UserId = targetUserId.Value,
                Outcome = "explicitly_linked"
            };
        }

        if (ext is not null)
        {
            ext.LastSeenAt = DateTimeOffset.UtcNow;
            ext.ClaimsJson = BuildClaimsJson(email, name);
            await _db.SaveChangesAsync(cancellationToken);

            // An identity that was linked before the upstream verification was propagated can still heal the
            // local account: the provider asserts the same address it just authenticated. A mismatched address
            // is never marked verified (it may be an unrelated or mutable upstream profile value).
            await SyncVerifiedEmailAsync(ext.UserId, userEmail, emailVerifiedByProvider, cancellationToken);

            if (shouldEnsureClientAssignment)
            {
                await EnsureClientAssignmentAsync(ext.UserId, clientEntity!, provider, outcome: "linked", cancellationToken);
            }

            return new UserProvisioningResult
            {
                Success = true,
                UserId = ext.UserId,
                Outcome = "linked"
            };
        }

        if (allowEmailLinking && !string.IsNullOrWhiteSpace(userEmail))
        {
            // Account takeover hardening: only link an existing local account by email when the
            // upstream IdP asserts email_verified == true. Otherwise an attacker who controls an
            // unverified address at the external IdP could hijack a local account with that email.
            if (!emailVerifiedByProvider)
            {
                return new UserProvisioningResult
                {
                    Success = false,
                    ErrorCode = "email_not_verified",
                    ErrorMessage = "The external identity provider did not confirm the email address; email-based account linking is not allowed.",
                    Outcome = "email_not_verified"
                };
            }

            var existingUser = await FindUserByEmailAsync(userEmail!, cancellationToken);
            if (existingUser is not null)
            {
                // Linking to an existing account always requires the user to prove ownership of it
                // (see ExternalOidcHandler.ConfirmLinkAsync); there is no immediate email-based auto-link.
                return new UserProvisioningResult
                {
                    Success = true,
                    RequiresConfirmation = true,
                    ConfirmationModel = new ConfirmModel
                    {
                        Provider = provider,
                        Issuer = issuer,
                        Subject = subject,
                        TargetUserId = existingUser.Id,
                        ReturnUrl = returnUrl,
                        ClientId = clientId,
                        CorrelationId = correlationId,
                        Email = userEmail,
                        Name = userName
                    },
                    Outcome = "requires_confirm"
                };
            }
        }

        if (isPlatformLogin)
        {
            return new UserProvisioningResult
            {
                Success = false,
                ErrorCode = "platform_account_not_linked",
                ErrorMessage = "No local platform account is linked to this external identity.",
                Outcome = "platform_account_not_linked"
            };
        }

        if (allowAutoProvision)
        {
            // Auto-provisioning a brand-new user from an external IdP requires the upstream IdP to
            // assert email_verified == true. Provisioning on an unverified address would let an
            // attacker register a user identity under a victim's email at a third-party IdP.
            if (!emailVerifiedByProvider)
            {
                return new UserProvisioningResult
                {
                    Success = false,
                    ErrorCode = "email_not_verified",
                    ErrorMessage = "The external identity provider did not confirm the email address; email-based account linking is not allowed.",
                    Outcome = "email_not_verified"
                };
            }

            var tenantContextId = clientEntity?.TenantId ?? _tenantAccessor.CurrentTenant?.TenantId;
            var domainEnrollment = !isPlatformLogin && emailVerifiedByProvider && !string.IsNullOrWhiteSpace(userEmail)
                ? await _tenantDomainClaims.ResolveAutoJoinClaimAsync(userEmail!, cancellationToken)
                : null;

            if (domainEnrollment is not null && tenantContextId.HasValue && domainEnrollment.TenantId != tenantContextId.Value)
            {
                _logger.LogInformation(
                    "External domain enrollment skipped because claimed domain tenant {ClaimTenantId} does not match current tenant {CurrentTenantId}",
                    domainEnrollment.TenantId,
                    tenantContextId.Value);
                domainEnrollment = null;
            }

            var shouldAutoApprove = shouldEnsureClientAssignment || domainEnrollment is not null;

            if (shouldAutoApprove)
            {
                // Create registration and auto-approve it
                try
                {
                    // Auto-approval is a per-client opt-in. When enabled, treat this external sign-in as a
                    // client-scoped registration and associate the client so approval will grant assignment.
                    var registrationClientId = clientEntity?.Id;

                    var registrationResult = await _registrationService.CreateAndMaybeApproveRegistrationAsync(
                        userEmail ?? $"{provider}:{subject}",
                        null, // firstName - can be parsed from name if needed
                        null, // lastName
                        registrationClientId,
                        null, // no password for external IdP users
                        isExternalIdp: true,
                        autoApprove: true,
                        tenantSlug: null,
                        tenantName: null,
                        tenantDescription: null,
                        cancellationToken,
                        targetTenantId: domainEnrollment?.TenantId,
                        autoConfirmEmail: emailVerifiedByProvider);

                    if (registrationResult.Outcome == RegistrationOutcome.Approved && registrationResult.CreatedUserId.HasValue)
                    {
                        // Link external identity to the newly created and approved user
                        var newExt = new ExternalIdentity
                        {
                            Issuer = issuer,
                            Subject = subject,
                            UserId = registrationResult.CreatedUserId.Value,
                            ProviderName = provider,
                            ClaimsJson = BuildClaimsJson(userEmail, userName),
                            CreatedAt = DateTimeOffset.UtcNow,
                            LastSeenAt = DateTimeOffset.UtcNow
                        };
                        _db.ExternalIdentities.Add(newExt);
                        await _db.SaveChangesAsync(cancellationToken);

                        var autoApprovedUser = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == registrationResult.CreatedUserId.Value, cancellationToken);
                        if (autoApprovedUser is not null)
                        {
                            await _accountProvisioner.EnsureAsync(autoApprovedUser, autoApprovedUser.TenantId, clientEntity?.RealmId, isTenantAdmin: false, cancellationToken);
                        }

                        _logger.LogInformation("Auto-approved registration for external IdP user {Email} from provider {Provider}",
                            userEmail, provider);

                        return new UserProvisioningResult
                        {
                            Success = true,
                            UserId = registrationResult.CreatedUserId.Value,
                            Outcome = "auto_approved"
                        };
                    }

                    if (registrationResult.Outcome == RegistrationOutcome.PendingCreated || registrationResult.Outcome == RegistrationOutcome.PendingExisting)
                    {
                        return new UserProvisioningResult
                        {
                            Success = false,
                            Outcome = "registration_pending",
                            ErrorCode = "registration_pending",
                            ErrorMessage = "Your registration is pending approval. Please check your email for next steps."
                        };
                    }

                    if (registrationResult.Outcome == RegistrationOutcome.ExistingUser)
                    {
                        return new UserProvisioningResult
                        {
                            Success = false,
                            Outcome = "registration_exists",
                            ErrorCode = "registration_exists",
                            ErrorMessage = "An account with this email already exists. Please sign in instead."
                        };
                    }

                    // Fail closed on any unexpected registration outcome rather than falling through to direct provisioning.
                    _logger.LogWarning("Auto-approval returned unexpected outcome {Outcome} for provider {Provider}",
                        registrationResult.Outcome, provider);
                    return new UserProvisioningResult
                    {
                        Success = false,
                        Outcome = "auto_approval_failed",
                        ErrorCode = "auto_approval_failed",
                        ErrorMessage = "Unable to complete external sign-in registration. Please try again."
                    };
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Auto-approval failed for provider {Provider}; failing closed", provider);
                    return new UserProvisioningResult
                    {
                        Success = false,
                        Outcome = "auto_approval_failed",
                        ErrorCode = "auto_approval_failed",
                        ErrorMessage = "Unable to complete external sign-in registration. Please try again."
                    };
                }
            }

            // Standard auto-provisioning (no registration record, direct user creation)
            var autoProvisionedUserId = await AutoProvisionUserAsync(
                provider, issuer, subject, userEmail, userName, clientEntity, emailVerifiedByProvider, cancellationToken);
            if (autoProvisionedUserId is null)
            {
                // The asserted email or username belongs to an existing local user (this tenant) or account (another
                // tenant). Never attach an ExternalIdentity without proof-of-ownership confirmation.
                return new UserProvisioningResult
                {
                    Success = false,
                    ErrorCode = "account_exists",
                    ErrorMessage = "An account with this email already exists. Sign in with it and link this provider from your account.",
                    Outcome = "account_exists"
                };
            }

            if (shouldEnsureClientAssignment && clientEntity is not null)
            {
                await EnsureClientAssignmentAsync(autoProvisionedUserId.Value, clientEntity, provider, outcome: "auto_provisioned", cancellationToken);
            }

            return new UserProvisioningResult
            {
                Success = true,
                UserId = autoProvisionedUserId.Value,
                Outcome = "auto_provisioned"
            };
        }

        return new UserProvisioningResult
        {
            Success = false,
            ErrorCode = "policy_denied",
            ErrorMessage = "External sign-in is not allowed by client policy.",
            Outcome = "policy_denied"
        };
    }

    /// <returns>The newly created user id, or null when the identity collides with an existing local user or account.</returns>
    private async Task<Guid?> AutoProvisionUserAsync(
        string provider,
        string issuer,
        string subject,
        string? email,
        string? name,
        Client? clientEntity,
        bool emailVerifiedByProvider,
        CancellationToken cancellationToken)
    {
        var baseUsername = !string.IsNullOrEmpty(email) ? email : $"{provider}:{subject}";
        var normalizedEmail = EmailNormalizer.NormalizeForLookup(email);
        var usernameCandidate = normalizedEmail ?? baseUsername;

        var existingUser = await _db.Users.FirstOrDefaultAsync(
            u => u.Username == usernameCandidate || (normalizedEmail != null && u.NormalizedEmail == normalizedEmail),
            cancellationToken);
        if (existingUser is null && !string.IsNullOrWhiteSpace(email))
        {
            existingUser = await FindUserByEmailAsync(email, cancellationToken);
        }

        if (existingUser is not null)
        {
            // OIDC-1: never attach an ExternalIdentity to an existing local user during auto-provisioning,
            // even when AllowExternalEmailLinking is false. Proof of ownership is mandatory.
            _logger.LogWarning("External auto-provisioning refused for provider {Provider}: a local user already exists", provider);
            return null;
        }

        var tenantId = clientEntity?.TenantId
            ?? _tenantAccessor.CurrentTenant?.TenantId
            ?? Guid.Empty;

        if (await _accountProvisioner.FindConflictingAccountAsync(null, usernameCandidate, normalizedEmail, cancellationToken) is not null)
        {
            _logger.LogWarning("External auto-provisioning refused for provider {Provider}: the asserted identity belongs to an existing account", provider);
            return null;
        }

        string? emailForUser = email;
        if (!string.IsNullOrEmpty(email))
        {
            try
            {
                emailForUser = EmailNormalizer.FormatForStorage(email, required: true, out var normalizedFromFormat);
                normalizedEmail = normalizedFromFormat ?? normalizedEmail;
                usernameCandidate = normalizedEmail ?? usernameCandidate;
            }
            catch (ValidationException)
            {
                emailForUser = null;
            }
        }

        var user = new User
        {
            TenantId = tenantId,
            Username = usernameCandidate,
            Email = emailForUser,
            EmailVerified = emailVerifiedByProvider,
            EmailVerifiedAt = emailVerifiedByProvider ? DateTimeOffset.UtcNow : null,
            Name = name ?? (emailForUser ?? baseUsername)
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync(cancellationToken);
        await _accountProvisioner.EnsureAsync(user, tenantId, clientEntity?.RealmId, isTenantAdmin: false, cancellationToken);

        if (!string.IsNullOrWhiteSpace(user.Email))
        {
            try
            {
                await _emailWorkflow.SendPrimaryAsync(user, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to dispatch confirmation email for externally provisioned user {UserId}", user.Id);
            }
        }

        var ext = new ExternalIdentity
        {
            Issuer = issuer,
            Subject = subject,
            UserId = user.Id,
            ProviderName = provider,
            ClaimsJson = BuildClaimsJson(email, name),
            CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        _db.ExternalIdentities.Add(ext);
        await _db.SaveChangesAsync(cancellationToken);

        // Auto-assign only for newly created users, and only when the resolved client opts in.
        if (clientEntity is not null && clientEntity.AutoAssignNewUsersToClient && user.TenantId == clientEntity.TenantId)
        {
            var exists = await _db.UserClientAssignments.AnyAsync(
                a => a.UserId == user.Id && a.ClientId == clientEntity.Id && a.RealmId == clientEntity.RealmId,
                cancellationToken);
            if (!exists)
            {
                _db.UserClientAssignments.Add(new UserClientAssignment
                {
                    UserId = user.Id,
                    ClientId = clientEntity.Id,
                    RealmId = clientEntity.RealmId,
                    IsActive = true
                });
                await _db.SaveChangesAsync(cancellationToken);

                _audit.Emit("external.client.auto_assign", new
                {
                    at = DateTimeOffset.UtcNow,
                    provider,
                    tenant_id = user.TenantId,
                    user_id = user.Id,
                    user_email_hash = _audit.HashValue(user.Email),
                    client_id = clientEntity.ClientId,
                    client_record_id = clientEntity.Id,
                    realm_id = clientEntity.RealmId,
                    source = "external.auto_provision"
                });
            }
        }

        return user.Id;
    }

    private async Task<User?> FindUserByEmailAsync(string email, CancellationToken ct)
    {
        var normalized = EmailNormalizer.NormalizeForLookup(email);
        if (string.IsNullOrEmpty(normalized))
            return null;

        var user = await _db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalized, ct);
        if (user is not null)
            return user;

        var alt = await _db.UserAlternativeEmails.AsNoTracking()
            .FirstOrDefaultAsync(a => a.NormalizedEmail == normalized && a.IsVerified, ct);
        if (alt is not null)
        {
            return await _db.Users.FirstOrDefaultAsync(u => u.Id == alt.UserId, ct);
        }

        return null;
    }

    /// <summary>
    /// Marks the local email verified when an already-linked external identity comes back with the same
    /// address and the provider asserts it is verified. The tenant user and the global account must agree:
    /// local password login reads the account flag, while the tenant profile displays the user flag.
    /// </summary>
    private async Task SyncVerifiedEmailAsync(
        Guid userId,
        string? providerEmail,
        bool emailVerifiedByProvider,
        CancellationToken cancellationToken)
    {
        if (!emailVerifiedByProvider || string.IsNullOrWhiteSpace(providerEmail))
        {
            return;
        }

        // The tenant filter is authoritative: a callback is handled in the tenant of the provider/client. A
        // user of another tenant is not reachable here, so this cannot update a foreign profile.
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || !EmailsMatch(user.Email, providerEmail))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var changed = false;
        if (!user.EmailVerified)
        {
            user.EmailVerified = true;
            user.EmailVerifiedAt = now;
            changed = true;
        }

        var accountId = user.UserAccountId ?? user.Id;
        var account = await _db.UserAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is not null && EmailsMatch(account.Email, user.Email) && !account.EmailVerified)
        {
            account.EmailVerified = true;
            account.EmailVerifiedAt = now;
            changed = true;
        }

        if (changed)
        {
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Marked the local email of external user {UserId} verified from the provider's verified email",
                userId);
        }
    }

    private static bool EmailsMatch(string? left, string? right)
    {
        var normalizedLeft = EmailNormalizer.NormalizeForLookup(left);
        var normalizedRight = EmailNormalizer.NormalizeForLookup(right);
        return normalizedLeft is not null
            && string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
    }

    private static string? BuildClaimsJson(string? email, string? name)
    {
        if (email is null && name is null)
            return null;
        return JsonSerializer.Serialize(new { email, name });
    }

    private static bool IsEmailVerifiedByProvider(IReadOnlyDictionary<string, string> mappedClaims)
    {
        if (!mappedClaims.TryGetValue("email_verified", out var value) || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private async Task EnsureClientAssignmentAsync(Guid userId, Client clientEntity, string provider, string outcome, CancellationToken ct)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return;

        if (user.TenantId != clientEntity.TenantId)
        {
            _logger.LogDebug(
                "External login client assignment backfill skipped due to tenant mismatch. Provider={Provider}, Outcome={Outcome}, UserId={UserId}, UserTenantId={UserTenantId}, ClientId={ClientId}, ClientRecordId={ClientRecordId}, ClientTenantId={ClientTenantId}",
                provider, outcome, userId, user.TenantId, clientEntity.ClientId, clientEntity.Id, clientEntity.TenantId);
            return;
        }

        var exists = await _db.UserClientAssignments.AnyAsync(
            a => a.UserId == userId && a.ClientId == clientEntity.Id && a.RealmId == clientEntity.RealmId && a.IsActive,
            ct);
        if (exists)
        {
            _logger.LogDebug(
                "External login client assignment already present. Provider={Provider}, Outcome={Outcome}, UserId={UserId}, TenantId={TenantId}, ClientId={ClientId}, ClientRecordId={ClientRecordId}, RealmId={RealmId}",
                provider, outcome, userId, user.TenantId, clientEntity.ClientId, clientEntity.Id, clientEntity.RealmId);
            return;
        }

        _db.UserClientAssignments.Add(new UserClientAssignment
        {
            UserId = userId,
            ClientId = clientEntity.Id,
            RealmId = clientEntity.RealmId,
            IsActive = true
        });
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "External login backfilled missing client assignment. Provider={Provider}, Outcome={Outcome}, UserId={UserId}, TenantId={TenantId}, ClientId={ClientId}, ClientRecordId={ClientRecordId}, RealmId={RealmId}",
            provider, outcome, userId, user.TenantId, clientEntity.ClientId, clientEntity.Id, clientEntity.RealmId);

        _audit.Emit("external.client.auto_assign", new
        {
            at = DateTimeOffset.UtcNow,
            provider,
            tenant_id = user.TenantId,
            user_id = userId,
            user_email_hash = _audit.HashValue(user.Email),
            client_id = clientEntity.ClientId,
            client_record_id = clientEntity.Id,
            realm_id = clientEntity.RealmId,
            source = "external.ensure_assignment"
        });
    }
}
