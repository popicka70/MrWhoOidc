using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using MrWhoOidc.Auth.Licensing.Entities;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Persistence.Configurations;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services;
using Microsoft.Extensions.Logging;

namespace MrWhoOidc.Auth.Persistence;

public class AuthDbContext : DbContext, IDataProtectionKeyContext
{
    private ILogger<AuthDbContext>? _logger;
    private readonly ITenantAccessor? _tenantAccessor;
    private readonly ISecretProtector? _secretProtector;
    private readonly bool _tenantFilterFailOpen;

    public AuthDbContext(DbContextOptions<AuthDbContext> options)
        : base(options)
    {
    }

    public AuthDbContext(DbContextOptions<AuthDbContext> options, ITenantAccessor? tenantAccessor)
        : base(options)
    {
        _tenantAccessor = tenantAccessor;
    }

    public AuthDbContext(DbContextOptions<AuthDbContext> options, ITenantAccessor? tenantAccessor, ISecretProtector? secretProtector)
        : base(options)
    {
        _tenantAccessor = tenantAccessor;
        _secretProtector = secretProtector;
    }

    [ActivatorUtilitiesConstructor]
    public AuthDbContext(
        DbContextOptions<AuthDbContext> options,
        ITenantAccessor? tenantAccessor,
        ISecretProtector? secretProtector,
        TenantFilterOptions? tenantFilterOptions = null)
        : base(options)
    {
        _tenantAccessor = tenantAccessor;
        _secretProtector = secretProtector;
        _tenantFilterFailOpen = tenantFilterOptions?.FailOpen ?? false;
    }

    // Multi-tenancy
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantIcon> TenantIcons => Set<TenantIcon>();
    public DbSet<TenantAuditLog> TenantAuditLogs => Set<TenantAuditLog>();

    public DbSet<UserAccount> UserAccounts => Set<UserAccount>();
    public DbSet<UserTenantMembership> UserTenantMemberships => Set<UserTenantMembership>();
    public DbSet<TenantInvitation> TenantInvitations => Set<TenantInvitation>();
    public DbSet<TenantDomainClaim> TenantDomainClaims => Set<TenantDomainClaim>();
    public DbSet<User> Users => Set<User>();
    public DbSet<WebAuthnCredential> WebAuthnCredentials => Set<WebAuthnCredential>();
    public DbSet<Client> Clients => Set<Client>();
    public DbSet<PairwiseSubjectIdentifier> PairwiseSubjectIdentifiers => Set<PairwiseSubjectIdentifier>();
    public DbSet<ClientSecret> ClientSecrets => Set<ClientSecret>();
    public DbSet<SigningKey> SigningKeys => Set<SigningKey>();
    public DbSet<AuthorizationCode> AuthorizationCodes => Set<AuthorizationCode>();
    public DbSet<Consent> Consents => Set<Consent>();
    public DbSet<Token> Tokens => Set<Token>();
    public DbSet<RevocationAudit> RevocationAudits => Set<RevocationAudit>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<PushedAuthorizationRequest> PushedAuthorizationRequests => Set<PushedAuthorizationRequest>();
    // New: Device Authorization Grant (RFC 8628)
    public DbSet<DeviceCodeEntry> DeviceCodes => Set<DeviceCodeEntry>();
    public DbSet<Realm> Realms => Set<Realm>();
    // New: roles/scopes and assignments
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Scope> Scopes => Set<Scope>();
    public DbSet<ClientScope> ClientScopes => Set<ClientScope>();
    public DbSet<UserAlternativeEmail> UserAlternativeEmails => Set<UserAlternativeEmail>();
    public DbSet<EmailConfirmation> EmailConfirmations => Set<EmailConfirmation>();
    public DbSet<UserClientAssignment> UserClientAssignments => Set<UserClientAssignment>();
    public DbSet<UserRoleAssignment> UserRoleAssignments => Set<UserRoleAssignment>();
    // New: split role assignments
    public DbSet<UserRealmRoleAssignment> UserRealmRoleAssignments => Set<UserRealmRoleAssignment>();
    public DbSet<UserClientRoleAssignment> UserClientRoleAssignments => Set<UserClientRoleAssignment>();
    // New: registrations
    public DbSet<Registration> Registrations => Set<Registration>();
    // New: IdP chaining
    public DbSet<IdentityProvider> IdentityProviders => Set<IdentityProvider>();
    public DbSet<ClientIdentityProvider> ClientIdentityProviders => Set<ClientIdentityProvider>();
    public DbSet<IdentityProviderClaimMapping> IdentityProviderClaimMappings => Set<IdentityProviderClaimMapping>();
    public DbSet<IdentityProviderKey> IdentityProviderKeys => Set<IdentityProviderKey>();
    // New: Client JWKS history (for admin diagnostics)
    public DbSet<ClientJwksHistory> ClientJwksHistories => Set<ClientJwksHistory>();
    // New: External identities (issuer+sub linkage)
    public DbSet<ExternalIdentity> ExternalIdentities => Set<ExternalIdentity>();
    // New: Back-channel logout outbox
    public DbSet<BackchannelLogoutNotification> BackchannelLogoutNotifications => Set<BackchannelLogoutNotification>();
    // New: Opaque logout redirect references (post_logout_redirect_uri indirection)
    public DbSet<LogoutRedirectReference> LogoutRedirectReferences => Set<LogoutRedirectReference>();
    // New: QR code login sessions
    public DbSet<QrLoginSession> QrLoginSessions => Set<QrLoginSession>();
    // New: server-side OP sessions (F1)
    public DbSet<OpSession> OpSessions => Set<OpSession>();
    public DbSet<OpSessionClient> OpSessionClients => Set<OpSessionClient>();
    // New: Tenant support access sessions (durable platform support records)
    public DbSet<TenantSupportAccessSession> TenantSupportAccessSessions => Set<TenantSupportAccessSession>();
    // New: real user impersonation sessions (platform admin acts as one tenant user)
    public DbSet<UserImpersonationSession> UserImpersonationSessions => Set<UserImpersonationSession>();
    // New: consent-based user assistance requests/sessions (user-initiated, helper-accepted)
    public DbSet<UserAssistanceSession> UserAssistanceSessions => Set<UserAssistanceSession>();
    public DbSet<ImpersonationAuditLog> ImpersonationAuditLogs => Set<ImpersonationAuditLog>();
    // New: Delegated access grants (user-to-user authority delegation)
    public DbSet<DelegatedAccessGrant> DelegatedAccessGrants => Set<DelegatedAccessGrant>();
    // New: Delegated access invitation tokens (single-use acceptance tokens)
    public DbSet<DelegatedAccessInvitationToken> DelegatedAccessInvitationTokens => Set<DelegatedAccessInvitationToken>();
    // New: Password reset tokens (global, tied to UserAccount)
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<UserAccountRecoveryCode> UserAccountRecoveryCodes => Set<UserAccountRecoveryCode>();
    // Licensing
    public DbSet<License> Licenses => Set<License>();
    public DbSet<LicenseHistoryEntry> LicenseHistory => Set<LicenseHistoryEntry>();
    public DbSet<FeatureUsageMetric> FeatureUsageMetrics => Set<FeatureUsageMetric>();
    public DbSet<LicenseLimit> LicenseLimits => Set<LicenseLimit>();
    // New: Configuration export/import audit logs
    public DbSet<MrWhoOidc.Auth.Seeding.ConfigurationAuditLog> ConfigurationAuditLogs => Set<MrWhoOidc.Auth.Seeding.ConfigurationAuditLog>();
    // New: Platform-wide settings (single-row table)
    public DbSet<PlatformSettings> PlatformSettings => Set<PlatformSettings>();
    // New: Initial access tokens for dynamic client registration (platform-managed)
    public DbSet<PlatformInitialAccessToken> PlatformInitialAccessTokens => Set<PlatformInitialAccessToken>();
    // New: Dynamic client registration tokens (RFC 7592)
    public DbSet<DynamicRegistrationToken> DynamicRegistrationTokens => Set<DynamicRegistrationToken>();
    // New: CIBA (Client Initiated Backchannel Authentication) requests
    public DbSet<CibaAuthenticationRequest> CibaAuthenticationRequests => Set<CibaAuthenticationRequest>();

    // IDataProtectionKeyContext requirement
    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; } = null!;

    /// <summary>
    /// Database-backed replacement for the small key/value subset of Redis used by the host
    /// (replay caches, nonces, rate-limit counters, distributed cache entries). See
    /// <c>IDistributedStateStore</c> in MrWhoOidc.WebAuth.
    /// </summary>
    public DbSet<DistributedStateEntry> DistributedStateEntries => Set<DistributedStateEntry>();

    /// <summary>The protector used for secrets at rest; null for design-time and protector-less test contexts.</summary>
    internal ISecretProtector? SecretProtectorForStorage => _secretProtector;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);

        // Upstream IdP client secrets in IdentityProvider.ConfigJson: protected at rest, plaintext in memory.
        optionsBuilder.AddInterceptors(ProviderConfigSecretInterceptor.Instance);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnsureUserPrimaryKeysAvailable();
        NormalizeEmailFields();
        ApplyTenantWriteGuards();
        ProtectStoredSecrets();
        ApplyTenantSoftDeleteCascade();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        EnsureUserPrimaryKeysAvailable();
        NormalizeEmailFields();
        ApplyTenantWriteGuards();
        ProtectStoredSecrets();
        ApplyTenantSoftDeleteCascade();
        return await base.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnsureUserPrimaryKeysAvailable();
        NormalizeEmailFields();
        ApplyTenantWriteGuards();
        ProtectStoredSecrets();
        ApplyTenantSoftDeleteCascade();
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// L2: soft delete cascade for Tenant entities.
    /// When a tenant is soft-deleted (Status=Deleted), sets the DeletedAt timestamp.
    /// Related entities with cascade delete (e.g., TenantIcon) are handled by EF Core.
    /// </summary>
    /// <remarks>
    /// Synchronous by design: it only stamps the change tracker, so the synchronous
    /// <see cref="SaveChanges(bool)"/> path can apply it without a sync-over-async database call.
    /// </remarks>
    private void ApplyTenantSoftDeleteCascade()
    {
        var deletedTenants = ChangeTracker.Entries<Tenant>()
            .Where(e => e.State == EntityState.Modified && e.Entity.Status == TenantStatus.Deleted)
            .ToList();

        if (deletedTenants.Count == 0)
        {
            return;
        }

        foreach (var tenantEntry in deletedTenants)
        {
            if (tenantEntry.Entity.DeletedAt == null)
            {
                tenantEntry.Entity.DeletedAt = DateTimeOffset.UtcNow;
            }
        }
    }

    private void ApplyTenantWriteGuards()
    {
        // H1: an explicitly scoped cross-tenant path (platform-admin configuration import) lifts the guard.
        // BeginSystemScope() alone does NOT reach here: a cross-tenant READ never gains a cross-tenant WRITE.
        if (TenantFilterScope.AllowsCrossTenantWrites)
        {
            return;
        }

        var currentTenantId = TenantFilterTenantId;
        if (!currentTenantId.HasValue)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries()
            .Where(e => e.State == EntityState.Added || e.State == EntityState.Modified))
        {
            var tenantProperty = entry.Metadata.FindProperty("TenantId");
            if (tenantProperty is null)
            {
                continue;
            }

            var propertyEntry = entry.Property("TenantId");
            if (tenantProperty.ClrType == typeof(Guid))
            {
                var tenantId = (Guid)(propertyEntry.CurrentValue ?? Guid.Empty);
                if (entry.State == EntityState.Added && tenantId == Guid.Empty)
                {
                    propertyEntry.CurrentValue = currentTenantId.Value;
                    continue;
                }

                if (tenantId != currentTenantId.Value)
                {
                    throw new InvalidOperationException($"Refusing to save {entry.Metadata.ClrType.Name} for a different tenant.");
                }
            }
            else if (tenantProperty.ClrType == typeof(Guid?))
            {
                // Optional TenantId: a null value denotes intentional platform-wide
                // (tenant-less) scope and must be preserved as-is. Only guard against
                // writing to a *different* tenant than the current one.
                var tenantId = (Guid?)propertyEntry.CurrentValue;
                if (tenantId.HasValue && tenantId.Value != currentTenantId.Value)
                {
                    throw new InvalidOperationException($"Refusing to save {entry.Metadata.ClrType.Name} for a different tenant.");
                }
            }

            // Also validate reference navigations that point at a Tenant.
            foreach (var reference in entry.References)
            {
                if (reference.TargetEntry?.Entity is Tenant tenantEntity
                    && tenantEntity.Id != Guid.Empty
                    && tenantEntity.Id != currentTenantId.Value)
                {
                    throw new InvalidOperationException(
                        $"Refusing to save {entry.Metadata.ClrType.Name} with navigation to a different tenant.");
                }
            }
        }
    }

    private void ProtectStoredSecrets()
    {
        if (_secretProtector is null)
        {
            return;
        }

        foreach (var entry in ChangeTracker.Entries<SigningKey>()
            .Where(e => (e.State == EntityState.Added || e.State == EntityState.Modified) && !string.IsNullOrWhiteSpace(e.Entity.JwkJson)))
        {
            entry.Entity.JwkJson = _secretProtector.ProtectSigningKeyJwk(entry.Entity.JwkJson);
        }

        // Upstream-IdP keys are the private keys MrWhoOidc signs request objects with (same protection as SigningKey).
        foreach (var entry in ChangeTracker.Entries<IdentityProviderKey>()
            .Where(e => (e.State == EntityState.Added || e.State == EntityState.Modified) && !string.IsNullOrWhiteSpace(e.Entity.Jwk)))
        {
            entry.Entity.Jwk = _secretProtector.ProtectSigningKeyJwk(entry.Entity.Jwk);
        }

        foreach (var entry in ChangeTracker.Entries<UserAccount>()
            .Where(e => (e.State == EntityState.Added || e.State == EntityState.Modified) && !string.IsNullOrWhiteSpace(e.Entity.TotpSecret)))
        {
            entry.Entity.TotpSecret = _secretProtector.ProtectTotpSecret(entry.Entity.TotpSecret!);
        }

        foreach (var entry in ChangeTracker.Entries<User>()
            .Where(e => (e.State == EntityState.Added || e.State == EntityState.Modified) && !string.IsNullOrWhiteSpace(e.Entity.TotpSecret)))
        {
            entry.Entity.TotpSecret = _secretProtector.ProtectTotpSecret(entry.Entity.TotpSecret!);
        }
    }

    /// <summary>
    /// M-Probe: assigns a primary key to every pending <see cref="User"/> that does not have one yet.
    /// <para>
    /// This used to run a database probe on <em>every</em> save that touched a pending user, to detect a
    /// duplicate <c>User.Id</c> and silently reassign it. The probe cost one (occasionally two) extra
    /// database round trips on every user-inserting save, it could not see cross-tenant collisions (it ran
    /// through the tenant query filter), and silently reassigning a caller-supplied id could break the
    /// foreign keys that point at that user.
    /// <c>User.Id</c> is a UUIDv7 produced by <c>GuidHelper.NewId()</c> (122 random bits), so a collision is
    /// not a realistic event; a genuinely duplicated id now surfaces as the primary-key violation it always
    /// was instead of being papered over.
    /// </para>
    /// </summary>
    private void EnsureUserPrimaryKeysAvailable()
    {
        var pendingUsers = ChangeTracker.Entries<User>()
            .Where(e => e.State == EntityState.Added)
            .ToList();

        if (pendingUsers.Count == 0)
        {
            return;
        }

        var assigned = new HashSet<Guid>();

        foreach (var entry in pendingUsers)
        {
            if (entry.Entity.Id != Guid.Empty)
            {
                assigned.Add(entry.Entity.Id);
                continue;
            }

            Guid newId;
            while (true)
            {
                newId = GuidHelper.NewId();
                if (assigned.Add(newId))
                {
                    break;
                }
            }

            entry.Entity.Id = newId;
        }
    }

    private ILogger<AuthDbContext>? Logger => _logger ??= this.GetService<ILogger<AuthDbContext>>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Multi-tenancy: Tenant
        modelBuilder.Entity<Tenant>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Slug).IsRequired().HasMaxLength(100);
            b.Property(x => x.Name).IsRequired().HasMaxLength(200);
            b.Property(x => x.Description).HasMaxLength(500);
            b.Property(x => x.IssuerUri).IsRequired().HasMaxLength(500);
            b.Property(x => x.Status).IsRequired();
            b.Property(x => x.LogoUrl).HasMaxLength(200);
            b.Property(x => x.PrimaryColor).HasMaxLength(50);
            b.Property(x => x.AccentColor).HasMaxLength(50);
            b.Property(x => x.LoginTitle).HasMaxLength(200);
            b.Property(x => x.FaviconUrl).HasMaxLength(500);
            b.Property(x => x.TermsOfServiceUrl).HasMaxLength(500);
            b.Property(x => x.PrivacyPolicyUrl).HasMaxLength(500);
            b.Property(x => x.CustomCss).HasMaxLength(10000);
            b.Property(x => x.SettingsJson).HasMaxLength(4000);
            b.Property(x => x.AdminEmail).HasMaxLength(256);
            b.Property(x => x.BillingPlan).HasMaxLength(100);
            b.Property(x => x.MetadataJson).HasMaxLength(2000);
            b.HasIndex(x => x.Slug).IsUnique();
            // Unique index on Name (filtered to exclude nulls)
            b.HasIndex(x => x.Name).IsUnique().HasFilter("\"Name\" IS NOT NULL");
            b.HasIndex(x => x.Status);
            // Relationship to TenantIcon
            b.HasOne(x => x.TenantIcon)
                .WithOne(x => x.Tenant)
                .HasForeignKey<Tenant>(x => x.TenantIconId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Multi-tenancy: TenantIcon
        modelBuilder.Entity<TenantIcon>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.FileName).IsRequired().HasMaxLength(255);
            b.Property(x => x.ContentType).IsRequired().HasMaxLength(100);
            b.Property(x => x.FileData).IsRequired();
            b.Property(x => x.FileSize).IsRequired();
            b.Property(x => x.UploadedAt).IsRequired();
            b.HasIndex(x => x.TenantId);
            // Foreign key relationship
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // L4: Tenant Audit Log
        modelBuilder.Entity<TenantAuditLog>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.TenantId).IsRequired();
            b.Property(x => x.Action).IsRequired().HasMaxLength(50);
            b.Property(x => x.PerformedBy).HasMaxLength(200);
            b.Property(x => x.ChangesJson).HasMaxLength(4000);
            b.Property(x => x.OccurredAt).IsRequired();
            b.HasIndex(x => x.TenantId);
            b.HasIndex(x => x.OccurredAt);
            b.HasIndex(x => x.Action);
        });

        modelBuilder.Entity<UserAccount>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Username).IsRequired().HasMaxLength(200);
            b.HasIndex(x => x.Username).IsUnique();
            b.Property(x => x.Email).HasMaxLength(256);
            b.Property(x => x.NormalizedEmail).HasMaxLength(256);
            // Unique index on NormalizedEmail (filtered to exclude nulls)
            b.HasIndex(x => x.NormalizedEmail)
                .IsUnique()
                .HasFilter("\"NormalizedEmail\" IS NOT NULL");
            b.Property(x => x.Name).HasMaxLength(200);
            b.Property(x => x.PasswordHash).IsRequired();
            b.Property(x => x.PasswordSalt).HasMaxLength(128);
            b.Property(x => x.HashAlgorithm).IsRequired().HasMaxLength(50);
            b.Property(x => x.SecurityStamp).HasMaxLength(200);
            b.Property(x => x.SettingsJson).HasMaxLength(4000);
            b.Property(x => x.TotpSecret).HasMaxLength(200);
            b.Property(x => x.TotpAlgorithm).HasMaxLength(16);
            b.Property(x => x.LockedOutUntil);
            // New global auth fields
            b.Property(x => x.FailedLoginAttempts).HasDefaultValue(0);
            b.Property(x => x.LastFailedLoginAt);
            b.Property(x => x.PasswordUpdatedAt);
            b.HasMany(x => x.TenantMemberships)
                .WithOne(x => x.UserAccount)
                .HasForeignKey(x => x.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserAccountRecoveryCode>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.CodeHash).IsRequired().HasMaxLength(64);
            b.HasIndex(x => new { x.UserAccountId, x.CodeHash }).IsUnique();
            b.HasOne<UserAccount>()
                .WithMany()
                .HasForeignKey(x => x.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserTenantMembership>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.DisplayName).HasMaxLength(200);
            b.Property(x => x.SettingsJson).HasMaxLength(2000);
            b.Property(x => x.Status)
                .HasConversion<string>()
                .HasMaxLength(50)
                .IsRequired();
            b.HasIndex(x => new { x.UserAccountId, x.TenantId }).IsUnique();
            b.HasIndex(x => x.TenantId);
            b.HasIndex(x => x.Status);
            b.HasOne(x => x.UserAccount)
                .WithMany(x => x.TenantMemberships)
                .HasForeignKey(x => x.UserAccountId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.Tenant)
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.DefaultRealm)
                .WithMany()
                .HasForeignKey(x => x.DefaultRealmId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<TenantInvitation>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Email).IsRequired().HasMaxLength(256);
            b.Property(x => x.NormalizedEmail).IsRequired().HasMaxLength(256);
            b.Property(x => x.TokenHash).IsRequired().HasMaxLength(128);
            b.Property(x => x.DisplayName).HasMaxLength(200);
            b.Property(x => x.InvitedByUsername).HasMaxLength(256);
            b.Property(x => x.RevocationReason).HasMaxLength(500);
            b.Property(x => x.SettingsJson).HasMaxLength(2000);
            b.Property(x => x.Status)
                .HasConversion<string>()
                .HasMaxLength(50)
                .IsRequired();
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.NormalizedEmail, x.Status });
            b.HasIndex(x => x.ExpiresAt);
            b.HasOne(x => x.Tenant)
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.DefaultRealm)
                .WithMany()
                .HasForeignKey(x => x.DefaultRealmId)
                .OnDelete(DeleteBehavior.SetNull);
            b.HasOne(x => x.AcceptedByUserAccount)
                .WithMany()
                .HasForeignKey(x => x.AcceptedByUserAccountId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<TenantDomainClaim>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Domain).IsRequired().HasMaxLength(253);
            b.Property(x => x.NormalizedDomain).IsRequired().HasMaxLength(253);
            b.Property(x => x.Status)
                .HasConversion<string>()
                .HasMaxLength(50)
                .IsRequired();
            b.Property(x => x.EnrollmentMode)
                .HasConversion<string>()
                .HasMaxLength(50)
                .IsRequired();
            b.Property(x => x.VerificationToken).HasMaxLength(128);
            b.Property(x => x.VerificationDnsName).HasMaxLength(300);
            b.Property(x => x.VerificationDnsValue).HasMaxLength(300);
            b.Property(x => x.CreatedByUsername).HasMaxLength(256);
            b.Property(x => x.RevocationReason).HasMaxLength(500);
            b.Property(x => x.SettingsJson).HasMaxLength(2000);
            b.HasIndex(x => new { x.TenantId, x.NormalizedDomain });
            b.HasIndex(x => x.NormalizedDomain)
                .IsUnique()
                .HasFilter("\"Status\" <> 'Revoked'");
            b.HasIndex(x => x.Status);
            b.HasOne(x => x.Tenant)
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<User>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Username).IsRequired().HasMaxLength(200);
            b.Property(x => x.Email).HasMaxLength(256);
            b.Property(x => x.NormalizedEmail).HasMaxLength(256);
            b.Property(x => x.Name).HasMaxLength(200);
            b.Property(x => x.Status).HasDefaultValue(UserStatus.Active);
            b.HasIndex(x => new { x.TenantId, x.Username }).IsUnique();
            b.HasIndex(x => new { x.TenantId, x.NormalizedEmail }).IsUnique();
            // One user per account per tenant; the link is what account pages and login resolve through.
            b.HasOne<UserAccount>()
                .WithMany()
                .HasForeignKey(x => x.UserAccountId)
                .OnDelete(DeleteBehavior.SetNull);
            b.HasIndex(x => new { x.TenantId, x.UserAccountId })
                .IsUnique()
                .HasFilter("\"UserAccountId\" IS NOT NULL");
            b.HasMany(x => x.AlternativeEmails)
                .WithOne()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            // TOTP
            b.Property(x => x.TotpSecret).HasMaxLength(200);
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        modelBuilder.Entity<Realm>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Name).IsRequired().HasMaxLength(100);
            b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
            b.Property(x => x.DisplayName).HasMaxLength(200);
            b.Property(x => x.AllowUnconfirmedLogin).HasDefaultValue(true).IsRequired();
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        // New: Role per realm
        modelBuilder.Entity<Role>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Name).IsRequired().HasMaxLength(100);
            b.Property(x => x.DisplayName).HasMaxLength(200);
            b.HasIndex(x => new { x.RealmId, x.Name }).IsUnique();
            b.HasOne<Realm>()
                .WithMany()
                .HasForeignKey(x => x.RealmId)
                .OnDelete(DeleteBehavior.Cascade);
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        // New: Scope catalog
        modelBuilder.Entity<Scope>(b =>
        {
            b.HasKey(x => x.Name);
            b.Property(x => x.Name).HasMaxLength(100);
            b.Property(x => x.Description).HasMaxLength(200);

            // Multi-tenancy support
            // Composite unique index for tenant-scoped scopes: (TenantId, Name)
            b.HasIndex(x => new { x.TenantId, x.Name })
                .IsUnique()
                .HasFilter("\"TenantId\" IS NOT NULL");

            // Unique index for global scopes: Name must be unique among global scopes
            b.HasIndex(x => x.Name)
                .IsUnique()
                .HasFilter("\"TenantId\" IS NULL AND \"IsGlobal\" = true");

            // FK to Tenant for tenant-scoped scopes
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired(false); // Nullable for global scopes

            b.HasIndex(x => x.TenantId);
        });

        modelBuilder.Entity<Client>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.ClientId).IsRequired().HasMaxLength(200);
            b.HasIndex(x => x.ClientId).IsUnique();
#pragma warning disable CS0618 // Type or member is obsolete - retained for backward compatibility
            b.Property(x => x.ClientSecretHash).HasMaxLength(500);
#pragma warning restore CS0618 // Type or member is obsolete
            b.Property(x => x.RealmId).IsRequired();
            b.HasIndex(x => x.RealmId);
            b.Property(x => x.IntrospectionAudiencesJson).HasMaxLength(2000);
            // New: per-client public keys (for private_key_jwt and JAR)
            b.Property(x => x.PublicJwksJson).HasMaxLength(8000);
            b.Property(x => x.PublicJwksUri).HasMaxLength(2000);
            b.Property(x => x.TokenEndpointAuthMethod).HasMaxLength(50);
            b.Property(x => x.GrantTypesJson).HasMaxLength(1000);
            b.Property(x => x.RegistrationSource).HasMaxLength(20);
            b.Property(x => x.ResponseTypesJson).HasMaxLength(1000);
            b.Property(x => x.ClientUri).HasMaxLength(2000);
            b.Property(x => x.LogoUri).HasMaxLength(2000);
            b.Property(x => x.Scope).HasMaxLength(1000);
            b.Property(x => x.ContactsJson).HasMaxLength(2000);
            b.Property(x => x.TosUri).HasMaxLength(2000);
            b.Property(x => x.PolicyUri).HasMaxLength(2000);
            b.Property(x => x.SoftwareId).HasMaxLength(200);
            b.Property(x => x.SoftwareVersion).HasMaxLength(100);
            b.Property(x => x.ApplicationType).HasMaxLength(20);
            // New: per-client PAR requirement and introspection shaping/mTLS
            b.Property(x => x.RequirePar).HasDefaultValue(false);
            b.Property(x => x.IntrospectionResponseFieldsJson).HasMaxLength(2000);
            b.Property(x => x.IntrospectionMtlsThumbprintsJson).HasMaxLength(2000);
            // New: per-client allowed redirect URIs
            b.Property(x => x.AllowedLoginRedirectUrisJson).HasMaxLength(4000);
            b.Property(x => x.AllowedLogoutRedirectUrisJson).HasMaxLength(4000);

            // New: OIDC subject identifiers
            b.Property(x => x.SubjectType)
                .IsRequired()
                .HasMaxLength(20)
                .HasDefaultValue(OidcConstants.SubjectTypes.Public);
            b.Property(x => x.SectorIdentifierUri).HasMaxLength(2000);
            // New: login methods toggles
            b.Property(x => x.AllowLocalLogin).HasDefaultValue(true);
            b.Property(x => x.AllowExternalIdp).HasDefaultValue(true);
            b.Property(x => x.AllowQrLogin).HasDefaultValue(false);
            // New: UI login style scheme key
            b.Property(x => x.LoginStyleKey).HasMaxLength(50);
            // New: M2M policy knobs
            b.Property(x => x.M2MAllowedAudiencesJson).HasMaxLength(2000);
            b.Property(x => x.M2MAccessTokenLifetimeSeconds);
            b.Property(x => x.AllowClientSecretBasic).HasDefaultValue(true);
            b.Property(x => x.AllowClientSecretPost).HasDefaultValue(true);
            b.Property(x => x.AllowPrivateKeyJwt).HasDefaultValue(true);
            b.Property(x => x.M2MMtlsThumbprintsJson).HasMaxLength(2000);
            // New: external user provisioning/linking policies
            // Defaults changed to false (secure-by-default) — aligns DB column default with the
            // CLR property initializer. Operators must opt in to email linking / auto-provision.
            b.Property(x => x.AllowExternalAutoProvision).HasDefaultValue(false);
            b.Property(x => x.AllowExternalEmailLinking).HasDefaultValue(false);
#pragma warning disable CS0618 // obsolete column kept for rolling-deploy safety
            b.Property(x => x.RequireEmailLinkConfirmation).HasDefaultValue(true);
#pragma warning restore CS0618
            // New: Front-channel logout
            b.Property(x => x.FrontChannelLogoutUri).HasMaxLength(2000);
            b.Property(x => x.FrontChannelLogoutSessionRequired).HasDefaultValue(true);

            // New: Back-channel logout
            b.Property(x => x.BackChannelLogoutUri).HasMaxLength(2000);
            b.Property(x => x.BackChannelLogoutSessionRequired).HasDefaultValue(true);

            // F1: the per-client logout policy. The safe default is "end the refresh tokens on a sign-out".
            b.Property(x => x.RevokeRefreshOnLogout).HasDefaultValue(true);

            // OBO policy columns
            b.Property(x => x.OboEnabled);
            b.Property(x => x.OboAllowedSourceAudiencesJson).HasMaxLength(2000);
            b.Property(x => x.OboAllowedTargetAudiencesJson).HasMaxLength(2000);
            b.Property(x => x.OboAllowedScopesJson).HasMaxLength(2000);
            b.Property(x => x.OboMaxDelegationDepth);
            b.Property(x => x.OboMaxLifetimeMinutes);
            b.Property(x => x.OboDpopMode);
            b.Property(x => x.OboAllowedCallersJson).HasMaxLength(2000);

            b.Property(x => x.AutoAssignNewUsersToClient).HasDefaultValue(false);

            // Grant type policy: secure by default (#3). Rows created before migration ClientScopeAndGrantDefaults keep
            // their stored values; creation paths set the flags from the client's grant types.
            b.Property(x => x.AllowClientCredentials).HasDefaultValue(false);
            b.Property(x => x.AllowDeviceAuthorization).HasDefaultValue(false);
            b.Property(x => x.AllowCiba).HasDefaultValue(false);

            b.HasOne<Realm>()
                .WithMany()
                .HasForeignKey(x => x.RealmId)
                .OnDelete(DeleteBehavior.Cascade);
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        // New: Pairwise subject identifiers (tenant-scoped, per user+sector)
        modelBuilder.Entity<PairwiseSubjectIdentifier>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.TenantId).IsRequired();
            b.Property(x => x.UserId).IsRequired();
            b.Property(x => x.SectorIdentifier).IsRequired().HasMaxLength(255);
            b.Property(x => x.Subject).IsRequired().HasMaxLength(200);
            b.Property(x => x.CreatedAtUtc).IsRequired();

            b.HasIndex(x => new { x.TenantId, x.UserId, x.SectorIdentifier })
                .IsUnique()
                .HasDatabaseName("UX_PairwiseSubjectIdentifiers_Tenant_User_Sector");
            b.HasIndex(x => new { x.TenantId, x.Subject })
                .IsUnique()
                .HasDatabaseName("UX_PairwiseSubjectIdentifiers_Tenant_Subject");

            b.HasIndex(x => x.TenantId);
            b.HasIndex(x => x.UserId);

            b.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // New: Client JWKS history
        modelBuilder.Entity<ClientJwksHistory>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.JwksJson).IsRequired().HasMaxLength(8000);
            b.Property(x => x.Source).HasMaxLength(50);
            b.Property(x => x.Hash).HasMaxLength(64);
            b.Property(x => x.CreatedAt).IsRequired();
            b.HasIndex(x => new { x.ClientId, x.CreatedAt });
            b.HasOne<Client>()
                .WithMany()
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // New: ClientScopes mapping (ClientId -> ScopeName)
        modelBuilder.Entity<ClientScope>(b =>
        {
            b.HasKey(x => new { x.ClientId, x.ScopeName });
            b.HasOne<Client>()
                .WithMany()
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Scope>()
                .WithMany()
                .HasForeignKey(x => x.ScopeName)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // New: ClientSecret (overlapping secrets with expiry)
        modelBuilder.Entity<ClientSecret>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.SecretHash).IsRequired().HasMaxLength(500);
            b.Property(x => x.Description).HasMaxLength(100);
            b.Property(x => x.CreatedBy).HasMaxLength(200);
            b.Property(x => x.ActivatedBy).HasMaxLength(200);
            b.Property(x => x.RevokedBy).HasMaxLength(200);

            // Performance index for validation queries (active secrets)
            b.HasIndex(x => new { x.ClientId, x.ActivatedAtUtc, x.RevokedAtUtc, x.ExpiresAtUtc })
                .HasDatabaseName("IX_ClientSecrets_Active");

            // Uniqueness: Only one primary secret per client (if not revoked)
            b.HasIndex(x => new { x.ClientId, x.IsPrimary })
                .IsUnique()
                .HasFilter("\"IsPrimary\" = TRUE AND \"RevokedAtUtc\" IS NULL")
                .HasDatabaseName("IX_ClientSecrets_PrimaryPerClient");

            b.HasOne(x => x.Client)
                .WithMany(x => x.ClientSecrets)
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // New: Alternative emails
        modelBuilder.Entity<UserAlternativeEmail>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Email).IsRequired().HasMaxLength(256);
            b.Property(x => x.NormalizedEmail).IsRequired().HasMaxLength(256);
            b.HasIndex(x => new { x.UserId, x.NormalizedEmail }).IsUnique();
            b.HasIndex(x => x.NormalizedEmail).IsUnique();
        });

        modelBuilder.Entity<EmailConfirmation>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.TokenHash).IsRequired().HasMaxLength(100);
            b.Property(x => x.Purpose).IsRequired().HasMaxLength(50);
            b.Property(x => x.Email).IsRequired().HasMaxLength(256);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.HasIndex(x => new { x.UserId, x.Purpose, x.Email })
                .HasDatabaseName("IX_EmailConfirmations_UserPurposeEmail");
            // M-Idx: the expiry sweep filters on ExpiresAt.
            b.HasIndex(x => x.ExpiresAt);
            b.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<UserAlternativeEmail>()
                .WithMany()
                .HasForeignKey(x => x.UserAlternativeEmailId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        // New: User-client assignment (optionally realm-bound)
        modelBuilder.Entity<UserClientAssignment>(b =>
        {
            b.HasKey(x => new { x.UserId, x.ClientId, x.RealmId });
            b.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Client>()
                .WithMany()
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Realm>()
                .WithMany()
                .HasForeignKey(x => x.RealmId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Legacy: User-role assignment per client + realm
        modelBuilder.Entity<UserRoleAssignment>(b =>
        {
            b.HasKey(x => new { x.UserId, x.RoleId, x.ClientId, x.RealmId });
            b.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Role>()
                .WithMany()
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Client>()
                .WithMany()
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Realm>()
                .WithMany()
                .HasForeignKey(x => x.RealmId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // New: User realm-role assignment (role granted directly in a realm)
        modelBuilder.Entity<UserRealmRoleAssignment>(b =>
        {
            b.HasKey(x => new { x.UserId, x.RoleId, x.RealmId });
            b.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Role>()
                .WithMany()
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Realm>()
                .WithMany()
                .HasForeignKey(x => x.RealmId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // New: User client-role assignment (role granted for a specific client)
        modelBuilder.Entity<UserClientRoleAssignment>(b =>
        {
            b.HasKey(x => new { x.UserId, x.RoleId, x.ClientId });
            b.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Role>()
                .WithMany()
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Client>()
                .WithMany()
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // New: Registrations
        modelBuilder.Entity<Registration>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Email).IsRequired().HasMaxLength(256);
            b.Property(x => x.NormalizedEmail).IsRequired().HasMaxLength(256);
            b.Property(x => x.FirstName).HasMaxLength(100);
            b.Property(x => x.LastName).HasMaxLength(100);
            b.Property(x => x.PasswordHash).HasMaxLength(500);
            b.Property(x => x.State).IsRequired().HasMaxLength(20);
            b.Property(x => x.CreatedAt).IsRequired();
            b.HasIndex(x => x.NormalizedEmail);
            b.HasOne<Client>()
                .WithMany()
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.SetNull); // restore original behavior
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);

            // New: Tenant creation fields
            b.Property(x => x.IsTenantAdmin).HasDefaultValue(false);
            b.Property(x => x.IsPlatformRegistration).HasDefaultValue(false);
            b.Property(x => x.TenantSlug).HasMaxLength(100);
            b.Property(x => x.TenantName).HasMaxLength(200);
            b.Property(x => x.TenantDescription).HasMaxLength(500);
            b.HasIndex(x => new { x.IsPlatformRegistration, x.State });
            // Index for tenant slug uniqueness (only for tenant admin registrations)
            b.HasIndex(x => x.TenantSlug)
                .IsUnique()
                .HasFilter("\"TenantSlug\" IS NOT NULL")
                .HasDatabaseName("IX_Registrations_TenantSlug_Unique");
        });

        modelBuilder.Entity<SigningKey>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Kid).IsRequired();
            // JWK "use". Typically: "sig" (signing) or "enc" (encryption)
            b.Property(x => x.Use).IsRequired().HasMaxLength(10).HasDefaultValue("sig");
            b.HasIndex(x => x.Kid).IsUnique();
            // Multi-tenancy FK (nullable for backward compat)
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        modelBuilder.Entity<AuthorizationCode>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Code).IsRequired().HasMaxLength(200);
            b.HasIndex(x => x.Code).IsUnique();
            b.Property(x => x.ClientId);
            b.Property(x => x.RedirectUri).IsRequired();
            b.Property(x => x.ScopesJson).IsRequired();
            b.Property(x => x.CodeChallengeMethod).HasMaxLength(10);
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
            // M-Idx: the expiry sweep filters on ExpiresAt; without an index the cleanup scans the table.
            b.HasIndex(x => x.ExpiresAt);
        });

        modelBuilder.Entity<DeviceCodeEntry>(b =>
        {
            b.HasKey(x => x.Id);
            // M-Idx: the expiry sweep filters on ExpiresAt; without an index the cleanup scans the table.
            b.HasIndex(x => x.ExpiresAt);
            // M-Plain: the codes are no longer stored, so the unique indexes move to their lookup values. The legacy
            // columns keep a filtered unique index, which ignores the rows that no longer carry a code.
            b.HasIndex(x => x.DeviceCode).IsUnique().HasFilter("\"DeviceCode\" IS NOT NULL");
            b.HasIndex(x => x.DeviceCodeHash).IsUnique().HasFilter("\"DeviceCodeHash\" IS NOT NULL");
            b.HasIndex(x => x.UserCode).IsUnique().HasFilter("\"UserCode\" IS NOT NULL");
            b.HasIndex(x => x.UserCodeProtected).IsUnique().HasFilter("\"UserCodeProtected\" IS NOT NULL");
            // F1: the session that approved the device.
            b.HasIndex(x => x.SessionId);
        });

        modelBuilder.Entity<Consent>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.ClientId);
            b.HasIndex(x => new { x.UserId, x.ClientId }).IsUnique();
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        modelBuilder.Entity<Token>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Type).IsRequired().HasMaxLength(20);
            b.Property(x => x.TokenHash).IsRequired().HasMaxLength(200);
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.Property(x => x.ClientId).IsRequired();
            b.Property(x => x.ScopesJson).IsRequired();
            b.Property(x => x.Audience).HasMaxLength(200);
            b.Property(x => x.Jti).HasMaxLength(64);
            b.Property(x => x.CnfJkt).HasMaxLength(200);
            b.Property(x => x.CnfX5tS256).HasMaxLength(100);
            b.Property(x => x.ActJson);
            b.Property(x => x.DelegationDepth).HasDefaultValue(0);
            // Session metadata (Phase 5B Feature 3)
            b.Property(x => x.IpAddress).HasMaxLength(100);
            b.Property(x => x.UserAgent).HasMaxLength(500);
            b.HasIndex(x => new { x.UserId, x.ClientId, x.Type });
            b.HasIndex(x => new { x.TenantId, x.FamilyId })
                .HasFilter("\"FamilyId\" IS NOT NULL");
            b.HasIndex(x => new { x.Type, x.Jti, x.TenantId })
                .HasFilter("\"Jti\" IS NOT NULL AND \"RevokedAt\" IS NOT NULL");
            // M-Idx: the expiry sweep filters on Type + ExpiresAt. The index is NOT filtered on
            // "RevokedAt IS NULL" because the cleanup also deletes revoked rows.
            b.HasIndex(x => new { x.Type, x.ExpiresAt });
            // F1: the session revocation of the refresh tokens is a set-based update on this column.
            b.HasIndex(x => x.SessionId)
                .HasFilter("\"SessionId\" IS NOT NULL");
            // The session a token belongs to. The session is swept a day after it ended, so the reference is
            // cleared instead of blocking the delete.
            b.HasOne<OpSession>()
                .WithMany()
                .HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.SetNull);
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        modelBuilder.Entity<RevocationAudit>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.ClientId).IsRequired();
            b.Property(x => x.TokenHash).IsRequired().HasMaxLength(200);
            b.Property(x => x.TokenType).HasMaxLength(20);
            b.Property(x => x.IpAddress).HasMaxLength(100);
            b.HasIndex(x => new { x.TokenHash, x.ClientId });
        });

        modelBuilder.Entity<AuditEvent>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.EventType).IsRequired().HasMaxLength(120);
            b.Property(x => x.PayloadJson).IsRequired();
            b.Property(x => x.TraceId).HasMaxLength(128);
            b.Property(x => x.ActorHash).HasMaxLength(128);
            b.Property(x => x.IpHash).HasMaxLength(128);
            b.Property(x => x.OccurredAt).IsRequired();

            b.HasIndex(x => new { x.TenantId, x.OccurredAt })
                .IsDescending(false, true)
                .HasDatabaseName("IX_AuditEvents_Tenant_OccurredAt");
            b.HasIndex(x => new { x.EventType, x.OccurredAt })
                .IsDescending(false, true)
                .HasDatabaseName("IX_AuditEvents_Type_OccurredAt");
            b.HasIndex(x => x.TraceId)
                .HasDatabaseName("IX_AuditEvents_TraceId");

            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<PushedAuthorizationRequest>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.RequestUri).HasMaxLength(512);
            b.Property(x => x.ClientId).IsRequired();
            b.Property(x => x.RequestJson).IsRequired();
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.Consumed).IsRequired();
            b.HasIndex(x => x.ExpiresAt);
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        // New: IdentityProvider
        modelBuilder.Entity<IdentityProvider>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Name).IsRequired().HasMaxLength(150);
            b.HasIndex(x => new { x.TenantId, x.Name })
                .IsUnique()
                .HasFilter("\"TenantId\" IS NOT NULL")
                .HasDatabaseName("IX_IdentityProviders_TenantId_Name");
            b.HasIndex(x => x.Name)
                .IsUnique()
                .HasFilter("\"TenantId\" IS NULL")
                .HasDatabaseName("IX_IdentityProviders_Platform_Name");
            b.Property(x => x.DisplayName).HasMaxLength(200);
            b.Property(x => x.Type).IsRequired();
            b.Property(x => x.Enabled).HasDefaultValue(true);
            b.Property(x => x.IsDefault).HasDefaultValue(false);
            b.Property(x => x.LogoStorageType).HasDefaultValue(IdentityProviderLogoStorageType.None);
            b.Property(x => x.LogoUrl).HasMaxLength(2000);
            b.Property(x => x.SortOrder).HasDefaultValue(0);
            b.Property(x => x.ConfigJson).HasMaxLength(8000);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.UpdatedAt).IsRequired();
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        // New: ClientIdentityProvider mapping
        modelBuilder.Entity<ClientIdentityProvider>(b =>
        {
            b.HasKey(x => new { x.ClientId, x.IdentityProviderId });
            b.HasOne<Client>()
                .WithMany()
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne<IdentityProvider>()
                .WithMany()
                .HasForeignKey(x => x.IdentityProviderId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(x => x.Enabled).HasDefaultValue(true);
            b.Property(x => x.IsDefaultForClient).HasDefaultValue(false);
            b.Property(x => x.AutoRedirectIfSingle).HasDefaultValue(false);
            b.Property(x => x.RequiredAcr).HasMaxLength(100);
            b.Property(x => x.Order).HasDefaultValue(0);
        });

        // New: IdentityProviderClaimMapping
        modelBuilder.Entity<IdentityProviderClaimMapping>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasOne<IdentityProvider>()
                .WithMany()
                .HasForeignKey(x => x.IdentityProviderId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(x => x.ExternalClaim).IsRequired().HasMaxLength(200);
            b.Property(x => x.LocalClaim).IsRequired().HasMaxLength(200);
            b.Property(x => x.Transform).HasMaxLength(200);
            b.Property(x => x.Order).HasDefaultValue(0);
        });

        // New: IdentityProviderKey
        modelBuilder.Entity<IdentityProviderKey>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasOne<IdentityProvider>()
                .WithMany()
                .HasForeignKey(x => x.IdentityProviderId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(x => x.Purpose).IsRequired();
            b.Property(x => x.Jwk).IsRequired().HasMaxLength(8000);
            b.Property(x => x.Alg).IsRequired().HasMaxLength(20);
            b.Property(x => x.Active).HasDefaultValue(true);
            b.Property(x => x.Kid).HasMaxLength(200);
            b.Property(x => x.CreatedAt).IsRequired();
            b.HasIndex(x => new { x.IdentityProviderId, x.Kid })
                .HasDatabaseName("IX_IdentityProviderKeys_Provider_Kid_CI");
        });

        // New: ExternalIdentity linkage
        modelBuilder.Entity<ExternalIdentity>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Issuer).IsRequired().HasMaxLength(2000);
            b.Property(x => x.Subject).IsRequired().HasMaxLength(400);
            b.Property(x => x.ProviderName).HasMaxLength(150);
            b.Property(x => x.ClaimsJson).HasMaxLength(4000);
            b.HasIndex(x => new { x.Issuer, x.Subject }).IsUnique();
            b.HasOne<User>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // New: Back-channel logout outbox
        modelBuilder.Entity<BackchannelLogoutNotification>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.ClientId).IsRequired();
            b.Property(x => x.TargetUri).IsRequired().HasMaxLength(2000);
            b.Property(x => x.LogoutToken).IsRequired().HasMaxLength(8000);
            b.Property(x => x.Status).IsRequired().HasMaxLength(20);
            b.Property(x => x.AttemptCount).HasDefaultValue(0);
            b.Property(x => x.MaxAttempts).HasDefaultValue(5);
            b.Property(x => x.LastHttpStatus);
            b.Property(x => x.LastError).HasMaxLength(1000);
            b.Property(x => x.CreatedAt).IsRequired();
            b.HasIndex(x => new { x.Status, x.NextAttemptAt });
            b.HasIndex(x => x.ClientId);
            b.HasOne<Client>()
                .WithMany()
                .HasForeignKey(x => x.ClientDbId)
                .OnDelete(DeleteBehavior.Cascade);
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
        });

        // New: Logout redirect references (opaque indirection table)
        modelBuilder.Entity<LogoutRedirectReference>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasMaxLength(64);
            b.Property(x => x.ClientId).IsRequired().HasMaxLength(200);
            b.Property(x => x.RedirectUri).IsRequired().HasMaxLength(2000);
            b.Property(x => x.State).HasMaxLength(400);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.Used).HasDefaultValue(false);
            b.HasIndex(x => x.ExpiresAt);
        });

        // New: QR login sessions
        modelBuilder.Entity<QrLoginSession>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.SessionToken).HasMaxLength(128);
            b.Property(x => x.SessionTokenHash).HasMaxLength(64);
            b.Property(x => x.ClientId).IsRequired().HasMaxLength(200);
            b.Property(x => x.ReturnUrl).IsRequired().HasMaxLength(2000);
            b.Property(x => x.CodeChallenge).IsRequired().HasMaxLength(128);
            b.Property(x => x.CodeChallengeMethod).IsRequired().HasMaxLength(10);
            b.Property(x => x.State).IsRequired().HasMaxLength(1000);
            b.Property(x => x.Nonce).HasMaxLength(200);
            b.Property(x => x.Scope).IsRequired().HasMaxLength(1000);
            b.Property(x => x.Status).IsRequired();
            b.Property(x => x.UserId);
            b.Property(x => x.AuthorizationCode).HasMaxLength(200);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.ScannedAt);
            b.Property(x => x.AuthenticatedAt);
            b.Property(x => x.MobileUserAgent).HasMaxLength(500);
            b.Property(x => x.MobileIpAddress).HasMaxLength(100);
            b.Property(x => x.InitiatorSecretHash).HasMaxLength(64);
            b.Property(x => x.MatchCode).HasMaxLength(8);
            b.Property(x => x.InitiatorIpAddress).HasMaxLength(100);
            b.Property(x => x.InitiatorUserAgent).HasMaxLength(500);
            // M-Plain: the session token is no longer stored, so the unique index moves to its hash. Rows written
            // before the change keep a plaintext token (and no hash) until they expire; their lookup path stays
            // indexed by a filtered unique index, which ignores the rows that no longer carry a token.
            b.HasIndex(x => x.SessionToken).IsUnique().HasFilter("\"SessionToken\" IS NOT NULL");
            b.HasIndex(x => x.SessionTokenHash).IsUnique();
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
            b.HasIndex(x => new { x.Status, x.ExpiresAt });
        });

        // New: server-side OP sessions (F1)
        modelBuilder.Entity<OpSession>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Acr).HasMaxLength(100);
            b.Property(x => x.AmrJson).HasMaxLength(200);
            b.Property(x => x.UpstreamIdp).HasMaxLength(100);
            b.Property(x => x.IpHash).HasMaxLength(64);
            b.Property(x => x.UserAgent).HasMaxLength(500);
            b.Property(x => x.RevokedReason).HasMaxLength(200);
            b.Property(x => x.RevokedByLogout).HasDefaultValue(false);
            b.Property(x => x.AuthTime).IsRequired();
            b.Property(x => x.LastSeenAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.IdleExpiresAt).IsRequired();
            // Multi-tenancy FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
            b.HasIndex(x => x.UserId);
            // The cleanup sweep finds the sessions that are over.
            b.HasIndex(x => x.ExpiresAt);
        });

        modelBuilder.Entity<OpSessionClient>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.ClientId).IsRequired().HasMaxLength(200);
            b.Property(x => x.FirstSeenAt).IsRequired();
            b.HasOne<OpSession>()
                .WithMany()
                .HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => x.SessionId);
            b.HasIndex(x => new { x.SessionId, x.ClientId }).IsUnique();
            b.HasIndex(x => x.TenantId);
        });

        // F1: the session that approved the CIBA request.
        modelBuilder.Entity<CibaAuthenticationRequest>(b =>
        {
            b.HasIndex(x => x.SessionId);
        });

        // Distributed state (DB-backed replacement for the Redis key/value subset)
        modelBuilder.Entity<DistributedStateEntry>(b =>
        {
            b.HasKey(x => x.Key);
            b.Property(x => x.Key).IsRequired().HasMaxLength(DistributedStateEntry.MaxKeyLength);
            b.Property(x => x.Value).IsRequired();
            b.Property(x => x.ExpiresAtUtc).IsRequired();
            b.Property(x => x.CreatedAtUtc).IsRequired();
            b.HasIndex(x => x.ExpiresAtUtc);
        });

        // New: Configuration export/import audit logs
        modelBuilder.Entity<MrWhoOidc.Auth.Seeding.ConfigurationAuditLog>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Operation).IsRequired().HasMaxLength(20);
            b.Property(x => x.EntityType).IsRequired().HasMaxLength(50);
            b.Property(x => x.EntityIdentifier).HasMaxLength(200);
            b.Property(x => x.ExportMode).IsRequired().HasMaxLength(20);
            b.Property(x => x.Result).IsRequired().HasMaxLength(20);
            b.Property(x => x.ErrorDetails).HasMaxLength(4000);
            b.Property(x => x.ManifestChecksum).HasMaxLength(100);
            b.Property(x => x.PerformedBy).IsRequired().HasMaxLength(256);
            b.Property(x => x.IpAddress).HasMaxLength(100);
            b.Property(x => x.UserAgent).HasMaxLength(500);
            b.Property(x => x.Timestamp).IsRequired();
            b.HasIndex(x => new { x.TenantId, x.Timestamp })
                .IsDescending(false, true)
                .HasDatabaseName("IX_ConfigurationAuditLog_Tenant_Timestamp");
            b.HasIndex(x => new { x.Operation, x.Timestamp })
                .IsDescending(false, true)
                .HasDatabaseName("IX_ConfigurationAuditLog_Operation");
            // Optional tenant FK
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // New: Tenant support access sessions
        modelBuilder.Entity<TenantSupportAccessSession>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.PlatformAdminUserAccountId).IsRequired();
            b.Property(x => x.TenantId).IsRequired();
            b.Property(x => x.Mode).IsRequired();
            b.Property(x => x.Status).IsRequired();
            b.Property(x => x.Reason).IsRequired().HasMaxLength(500);
            b.Property(x => x.TicketReference).HasMaxLength(100);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.EndedAt);
            b.Property(x => x.RevokedAt);
            b.Property(x => x.RevokedByUserAccountId);
            b.Property(x => x.RevocationReason).HasMaxLength(500);
            b.Property(x => x.LastSeenAt);
            b.Property(x => x.CreatedFromIpHash).HasMaxLength(64);
            b.Property(x => x.UserAgentHash).HasMaxLength(64);
            b.Property(x => x.ConcurrencyToken).IsRequired().IsConcurrencyToken();
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TenantId);
            b.HasIndex(x => new { x.PlatformAdminUserAccountId, x.Status, x.ExpiresAt });
            b.HasIndex(x => new { x.TenantId, x.Status, x.ExpiresAt });
            b.HasIndex(x => new { x.Status, x.ExpiresAt });
            b.HasIndex(x => x.PlatformAdminUserAccountId)
                .IsUnique()
                .HasFilter("\"Status\" = 0")
                .HasDatabaseName("UX_TenantSupportAccessSessions_Active_PlatformAdmin");
        });

        // New: real user impersonation sessions
        modelBuilder.Entity<UserImpersonationSession>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.ActorUserAccountId).IsRequired();
            b.Property(x => x.ActorUserId).IsRequired();
            b.Property(x => x.ActorUsername).IsRequired().HasMaxLength(200);
            b.Property(x => x.TenantId).IsRequired();
            b.Property(x => x.TenantName).IsRequired().HasMaxLength(200);
            b.Property(x => x.TenantSlug).IsRequired().HasMaxLength(100);
            b.Property(x => x.TargetUserId).IsRequired();
            b.Property(x => x.TargetUserAccountId).IsRequired();
            b.Property(x => x.TargetUsername).IsRequired().HasMaxLength(200);
            b.Property(x => x.TargetDisplayName).HasMaxLength(200);
            b.Property(x => x.TargetSecurityStamp).HasMaxLength(200);
            b.Property(x => x.TargetOpSessionId).IsRequired();
            b.Property(x => x.Status).IsRequired();
            b.Property(x => x.Reason).IsRequired().HasMaxLength(500);
            b.Property(x => x.TicketReference).HasMaxLength(100);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.EndedAt);
            b.Property(x => x.RevokedAt);
            b.Property(x => x.RevokedByUserAccountId);
            b.Property(x => x.RevocationReason).HasMaxLength(500);
            b.Property(x => x.LastSeenAt);
            b.Property(x => x.CreatedFromIpHash).HasMaxLength(64);
            b.Property(x => x.UserAgentHash).HasMaxLength(64);
            b.Property(x => x.ConcurrencyToken).IsRequired().IsConcurrencyToken();
            b.Property(x => x.ActorAcr).HasMaxLength(100);
            b.Property(x => x.ActorAmrJson).HasMaxLength(200);
            b.Property(x => x.ActorIdp).HasMaxLength(100);
            b.HasOne<Tenant>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.ActorUserAccountId, x.Status, x.ExpiresAt });
            b.HasIndex(x => new { x.TenantId, x.Status, x.ExpiresAt });
            b.HasIndex(x => new { x.Status, x.ExpiresAt });
            b.HasIndex(x => x.TargetOpSessionId).IsUnique();
            b.HasIndex(x => x.ActorUserAccountId)
                .IsUnique()
                .HasFilter("\"Status\" = 0")
                .HasDatabaseName("UX_UserImpersonationSessions_Active_Actor");
            b.HasIndex(x => x.TargetUserId)
                .IsUnique()
                .HasFilter("\"Status\" = 0")
                .HasDatabaseName("UX_UserImpersonationSessions_Active_Target");
        });

        // New: consent-based user assistance requests/sessions
        modelBuilder.Entity<UserAssistanceSession>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.RequesterUserId).IsRequired();
            b.Property(x => x.RequesterUserAccountId).IsRequired();
            b.Property(x => x.RequesterUsername).IsRequired().HasMaxLength(200);
            b.Property(x => x.RequesterDisplayName).HasMaxLength(200);
            b.Property(x => x.HelperUserId).IsRequired();
            b.Property(x => x.HelperUserAccountId).IsRequired();
            b.Property(x => x.HelperUsername).IsRequired().HasMaxLength(200);
            b.Property(x => x.HelperEmail).HasMaxLength(256);
            b.Property(x => x.Mode).IsRequired();
            b.Property(x => x.RightsMode).IsRequired();
            b.Property(x => x.Status).IsRequired();
            b.Property(x => x.Reason).IsRequired().HasMaxLength(500);
            b.Property(x => x.TicketReference).HasMaxLength(100);
            b.Property(x => x.RequestedDurationMinutes).IsRequired();
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.AcceptedAt);
            b.Property(x => x.SessionExpiresAt);
            b.Property(x => x.EndedAt);
            b.Property(x => x.EndedByUserAccountId);
            b.Property(x => x.EndReason).HasMaxLength(500);
            b.Property(x => x.TargetOpSessionId);
            b.Property(x => x.TargetSecurityStamp).HasMaxLength(200);
            b.Property(x => x.ActorAcr).HasMaxLength(100);
            b.Property(x => x.ActorAmrJson).HasMaxLength(200);
            b.Property(x => x.ActorIdp).HasMaxLength(100);
            b.Property(x => x.InvitationTokenHash).HasMaxLength(128);
            b.Property(x => x.CreatedFromIpHash).HasMaxLength(64);
            b.Property(x => x.UserAgentHash).HasMaxLength(64);
            b.Property(x => x.LastSeenAt);
            b.Property(x => x.ConcurrencyToken).IsRequired().IsConcurrencyToken();
            b.Property(x => x.EffectiveRoleIdsJson).HasMaxLength(4000);
            b.HasOne(x => x.Tenant)
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.Status, x.SessionExpiresAt });
            b.HasIndex(x => new { x.HelperUserAccountId, x.Status });
            b.HasIndex(x => new { x.RequesterUserId, x.Status });
            b.HasIndex(x => x.InvitationTokenHash);
            b.HasIndex(x => x.TargetOpSessionId)
                .IsUnique()
                .HasFilter("\"TargetOpSessionId\" IS NOT NULL")
                .HasDatabaseName("UX_UserAssistanceSessions_TargetOpSessionId");
            b.HasIndex(x => x.RequesterUserId)
                .IsUnique()
                .HasFilter("\"Status\" IN (0, 1)")
                .HasDatabaseName("UX_UserAssistanceSessions_Open_Requester");
            b.HasIndex(x => x.HelperUserAccountId)
                .IsUnique()
                .HasFilter("\"Status\" = 1")
                .HasDatabaseName("UX_UserAssistanceSessions_Active_Helper");
        });

        // New: Delegated access grants
        modelBuilder.Entity<DelegatedAccessGrant>(b =>
        {
            b.ToTable(table =>
            {
                table.HasCheckConstraint(
                    "CK_DelegatedAccessGrants_DistinctParties",
                    "\"DelegatorUserAccountId\" <> \"DelegateUserAccountId\"");
                table.HasCheckConstraint(
                    "CK_DelegatedAccessGrants_NonEmptyCapabilities",
                    "\"CapabilitiesJson\" <> '[]'");
                table.HasCheckConstraint(
                    "CK_DelegatedAccessGrants_ValidTimeWindow",
                    "\"AcceptanceExpiresAt\" > \"CreatedAt\" AND \"AcceptanceExpiresAt\" <= \"ExpiresAt\"");
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.TenantId).IsRequired();
            b.Property(x => x.ClientId);
            b.Property(x => x.DelegatorUserAccountId).IsRequired();
            b.Property(x => x.DelegateUserAccountId).IsRequired();
            b.Property(x => x.Status).IsRequired();
            b.Property(x => x.CapabilitiesJson).IsRequired().HasMaxLength(8000);
            b.Property(x => x.ResourceConstraintsJson).IsRequired().HasMaxLength(8000);
            b.Property(x => x.Purpose).IsRequired().HasMaxLength(500);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.AcceptanceExpiresAt).IsRequired();
            b.Property(x => x.AcceptedAt);
            b.Property(x => x.StartsAt);
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.DeclinedAt);
            b.Property(x => x.RevokedAt);
            b.Property(x => x.RevokedByUserAccountId);
            b.Property(x => x.RevocationReason).HasMaxLength(500);
            b.Property(x => x.LastUsedAt);
            b.Property(x => x.UseCount);
            b.Property(x => x.Version).IsRequired().IsConcurrencyToken();
            b.HasOne(x => x.Tenant)
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Client)
                .WithMany()
                .HasForeignKey(x => x.ClientId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.DelegatorUserAccount)
                .WithMany()
                .HasForeignKey(x => x.DelegatorUserAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.DelegateUserAccount)
                .WithMany()
                .HasForeignKey(x => x.DelegateUserAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.RevokedByUserAccount)
                .WithMany()
                .HasForeignKey(x => x.RevokedByUserAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.TenantId, x.DelegatorUserAccountId, x.Status, x.ExpiresAt });
            b.HasIndex(x => new { x.TenantId, x.DelegateUserAccountId, x.Status, x.ExpiresAt });
            b.HasIndex(x => new { x.TenantId, x.ClientId, x.Status, x.ExpiresAt });
            b.HasIndex(x => new { x.Status, x.ExpiresAt });
        });

        // New: Delegated access invitation tokens
        modelBuilder.Entity<DelegatedAccessInvitationToken>(b =>
        {
            b.ToTable(table => table.HasCheckConstraint(
                "CK_DelegatedAccessInvitationTokens_ValidTimeWindow",
                "\"ExpiresAt\" > \"CreatedAt\""));
            b.HasKey(x => x.Id);
            b.Property(x => x.TenantId).IsRequired();
            b.Property(x => x.GrantId).IsRequired();
            b.Property(x => x.TokenHash).IsRequired().HasMaxLength(128);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.ExpiresAt).IsRequired();
            b.Property(x => x.ConsumedAt);
            b.Property(x => x.RevokedAt);
            b.HasOne(x => x.Tenant)
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.Grant)
                .WithMany()
                .HasForeignKey(x => x.GrantId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.HasIndex(x => new { x.GrantId, x.ConsumedAt, x.RevokedAt });
        });

        ApplyTenantQueryFilters(modelBuilder);
        ConfigureLicenseEntities(modelBuilder);
    }

    private Guid? TenantFilterTenantId => _tenantAccessor?.CurrentTenant?.TenantId;

    /// <summary>
    /// True when the tenant query filter must not restrict rows. The filter fails CLOSED by default: without a
    /// tenant, tenant-scoped rows are invisible. It is bypassed only when
    /// <list type="bullet">
    /// <item>the caller opened an explicit <see cref="TenantFilterScope.BeginSystemScope"/> (cross-tenant work);</item>
    /// <item>the context was constructed without any <see cref="ITenantAccessor"/> (design-time tooling and raw
    /// <c>new AuthDbContext(options)</c> instances are unscoped by construction; every DI-resolved context
    /// receives an accessor); or</item>
    /// <item>the operator enabled the emergency escape hatch <c>MultiTenancy:TenantFilterFailOpen</c> and no
    /// tenant is set (legacy fail-open behaviour).</item>
    /// </list>
    /// </summary>
    /// <summary>
    /// D17: for code that is legitimately keyed by something global (the authenticated subject, a user account) and
    /// must keep working on tenantless routes: opens an explicit <see cref="TenantFilterScope.BeginSystemScope"/>
    /// only when this context has no tenant, and returns null (filter unchanged) otherwise.
    /// Usage: <c>using var _ = db.BeginSystemScopeWhenTenantless();</c>
    /// </summary>
    public IDisposable? BeginSystemScopeWhenTenantless() =>
        TenantFilterTenantId.HasValue ? null : TenantFilterScope.BeginSystemScope();

    private bool TenantFilterBypassed =>
        TenantFilterScope.IsSystemScope
        || _tenantAccessor is null
        || (_tenantFilterFailOpen && _tenantAccessor.CurrentTenant is null);

    private void ApplyTenantQueryFilters(ModelBuilder modelBuilder)
    {
        ApplyRequiredTenantFilter<TenantIcon>(modelBuilder);
        ApplyRequiredTenantFilter<TenantAuditLog>(modelBuilder);
        ApplyRequiredTenantFilter<UserTenantMembership>(modelBuilder);
        ApplyRequiredTenantFilter<TenantInvitation>(modelBuilder);
        ApplyRequiredTenantFilter<TenantDomainClaim>(modelBuilder);
        ApplyRequiredTenantFilter<User>(modelBuilder);
        ApplyRequiredTenantFilter<WebAuthnCredential>(modelBuilder);
        ApplyRequiredTenantFilter<Realm>(modelBuilder);
        ApplyRequiredTenantFilter<Role>(modelBuilder);
        ApplyRequiredTenantFilter<Client>(modelBuilder);
        ApplyRequiredTenantFilter<PairwiseSubjectIdentifier>(modelBuilder);
        ApplyRequiredTenantFilter<EmailConfirmation>(modelBuilder);
        ApplyRequiredTenantFilter<AuthorizationCode>(modelBuilder);
        ApplyRequiredTenantFilter<Consent>(modelBuilder);
        ApplyRequiredTenantFilter<Token>(modelBuilder);
        ApplyRequiredTenantFilter<PushedAuthorizationRequest>(modelBuilder);
        ApplyRequiredTenantFilter<DeviceCodeEntry>(modelBuilder);
        ApplyRequiredTenantFilter<Registration>(modelBuilder);
        ApplyRequiredTenantFilter<BackchannelLogoutNotification>(modelBuilder);
        ApplyRequiredTenantFilter<QrLoginSession>(modelBuilder);
        ApplyRequiredTenantFilter<OpSession>(modelBuilder);
        ApplyRequiredTenantFilter<OpSessionClient>(modelBuilder);
        ApplyRequiredTenantFilter<CibaAuthenticationRequest>(modelBuilder);
        ApplyRequiredTenantFilter<ImpersonationAuditLog>(modelBuilder);
        ApplyRequiredTenantFilter<TenantSupportAccessSession>(modelBuilder);
        ApplyRequiredTenantFilter<UserImpersonationSession>(modelBuilder);
        ApplyRequiredTenantFilter<UserAssistanceSession>(modelBuilder);
        ApplyRequiredTenantFilter<DelegatedAccessGrant>(modelBuilder);
        ApplyRequiredTenantFilter<DelegatedAccessInvitationToken>(modelBuilder);

        ApplyOptionalTenantFilter<Scope>(modelBuilder);
        ApplyOptionalTenantFilter<SigningKey>(modelBuilder);
        ApplyOptionalTenantFilter<IdentityProvider>(modelBuilder);
        ApplyOptionalTenantFilter<AuditEvent>(modelBuilder);
        ApplyOptionalTenantFilter<MrWhoOidc.Auth.Seeding.ConfigurationAuditLog>(modelBuilder);
        ApplyOptionalTenantFilter<License>(modelBuilder);
        ApplyOptionalTenantFilter<FeatureUsageMetric>(modelBuilder);

        modelBuilder.Entity<ClientSecret>().HasQueryFilter(secret =>
            TenantFilterBypassed ||
            Set<Client>().Any(client => client.Id == secret.ClientId && client.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<ClientScope>().HasQueryFilter(clientScope =>
            TenantFilterBypassed ||
            Set<Client>().Any(client => client.Id == clientScope.ClientId && client.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<ClientJwksHistory>().HasQueryFilter(history =>
            TenantFilterBypassed ||
            Set<Client>().Any(client => client.Id == history.ClientId && client.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<ClientIdentityProvider>().HasQueryFilter(mapping =>
            TenantFilterBypassed ||
            Set<Client>().Any(client => client.Id == mapping.ClientId && client.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<UserAlternativeEmail>().HasQueryFilter(email =>
            TenantFilterBypassed ||
            Set<User>().Any(user => user.Id == email.UserId && user.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<ExternalIdentity>().HasQueryFilter(identity =>
            TenantFilterBypassed ||
            Set<User>().Any(user => user.Id == identity.UserId && user.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<UserClientAssignment>().HasQueryFilter(assignment =>
            TenantFilterBypassed ||
            Set<User>().Any(user => user.Id == assignment.UserId && user.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<UserRoleAssignment>().HasQueryFilter(assignment =>
            TenantFilterBypassed ||
            Set<User>().Any(user => user.Id == assignment.UserId && user.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<UserRealmRoleAssignment>().HasQueryFilter(assignment =>
            TenantFilterBypassed ||
            Set<User>().Any(user => user.Id == assignment.UserId && user.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<UserClientRoleAssignment>().HasQueryFilter(assignment =>
            TenantFilterBypassed ||
            Set<User>().Any(user => user.Id == assignment.UserId && user.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<IdentityProviderClaimMapping>().HasQueryFilter(mapping =>
            TenantFilterBypassed ||
            Set<IdentityProvider>().Any(provider => provider.Id == mapping.IdentityProviderId &&
                (provider.TenantId == null || provider.TenantId == TenantFilterTenantId)));

        modelBuilder.Entity<IdentityProviderKey>().HasQueryFilter(key =>
            TenantFilterBypassed ||
            Set<IdentityProvider>().Any(provider => provider.Id == key.IdentityProviderId &&
                (provider.TenantId == null || provider.TenantId == TenantFilterTenantId)));

        modelBuilder.Entity<RevocationAudit>().HasQueryFilter(audit =>
            TenantFilterBypassed ||
            Set<Client>().Any(client => client.ClientId == audit.ClientId && client.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<LogoutRedirectReference>().HasQueryFilter(reference =>
            TenantFilterBypassed ||
            Set<Client>().Any(client => client.ClientId == reference.ClientId && client.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<DynamicRegistrationToken>().HasQueryFilter(token =>
            TenantFilterBypassed ||
            Set<Client>().Any(client => client.ClientId == token.ClientId && client.TenantId == TenantFilterTenantId));

        modelBuilder.Entity<LicenseHistoryEntry>().HasQueryFilter(history =>
            TenantFilterBypassed ||
            Set<License>().Any(license => license.Id == history.LicenseId &&
                (license.TenantId == null || license.TenantId == TenantFilterTenantId)));

    }

    private void ApplyRequiredTenantFilter<TEntity>(ModelBuilder modelBuilder)
        where TEntity : class
    {
        modelBuilder.Entity<TEntity>().HasQueryFilter(entity =>
            TenantFilterBypassed ||
            EF.Property<Guid>(entity, "TenantId") == TenantFilterTenantId);
    }

    private void ApplyOptionalTenantFilter<TEntity>(ModelBuilder modelBuilder)
        where TEntity : class
    {
        modelBuilder.Entity<TEntity>().HasQueryFilter(entity =>
            TenantFilterBypassed ||
            EF.Property<Guid?>(entity, "TenantId") == null ||
            EF.Property<Guid?>(entity, "TenantId") == TenantFilterTenantId);
    }

    static void ConfigureLicenseEntities(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfiguration(new LicenseConfiguration());
        modelBuilder.ApplyConfiguration(new LicenseHistoryEntryConfiguration());
        modelBuilder.ApplyConfiguration(new FeatureUsageMetricConfiguration());
        modelBuilder.ApplyConfiguration(new LicenseLimitConfiguration());
    }

    void NormalizeEmailFields()
    {
        foreach (var entry in ChangeTracker.Entries<UserAccount>())
        {
            if (entry.State == EntityState.Added || entry.State == EntityState.Modified)
            {
                if (entry.State == EntityState.Added || entry.Property(nameof(UserAccount.Email)).IsModified)
                {
                    entry.Entity.Email = EmailNormalizer.FormatForStorage(entry.Entity.Email, required: false, out var normalized);
                    entry.Entity.NormalizedEmail = normalized;
                }
            }
        }

        foreach (var entry in ChangeTracker.Entries<User>())
        {
            if (entry.State == EntityState.Added || entry.State == EntityState.Modified)
            {
                if (entry.State == EntityState.Added || entry.Property(nameof(User.Email)).IsModified)
                {
                    entry.Entity.Email = EmailNormalizer.FormatForStorage(entry.Entity.Email, required: false, out var normalized);
                    entry.Entity.NormalizedEmail = normalized;
                }
            }
        }

        foreach (var entry in ChangeTracker.Entries<UserAlternativeEmail>())
        {
            if (entry.State == EntityState.Added || entry.State == EntityState.Modified)
            {
                if (entry.State == EntityState.Added || entry.Property(nameof(UserAlternativeEmail.Email)).IsModified)
                {
                    var formatted = EmailNormalizer.FormatForStorage(entry.Entity.Email, required: true, out var normalized)
                        ?? throw new ValidationException("Alternative email normalization returned null.");
                    entry.Entity.Email = formatted;
                    entry.Entity.NormalizedEmail = normalized ?? string.Empty;
                }
            }
        }

        foreach (var entry in ChangeTracker.Entries<Registration>())
        {
            if (entry.State == EntityState.Added || entry.State == EntityState.Modified)
            {
                if (entry.State == EntityState.Added || entry.Property(nameof(Registration.Email)).IsModified)
                {
                    var formatted = EmailNormalizer.FormatForStorage(entry.Entity.Email, required: true, out var normalized)
                        ?? throw new ValidationException("Registration email normalization returned null.");
                    entry.Entity.Email = formatted;
                    entry.Entity.NormalizedEmail = normalized ?? string.Empty;
                }
            }
        }
    }
}

public class UserAccount
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    [MaxLength(200)]
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    [MaxLength(128)]
    public string? PasswordSalt { get; set; }
    [MaxLength(50)]
    public string HashAlgorithm { get; set; } = "argon2id";
    [MaxLength(256)]
    public string? Email { get; set; }
    [MaxLength(256)]
    public string? NormalizedEmail { get; set; }
    public bool EmailVerified { get; set; }
    public DateTimeOffset? EmailVerifiedAt { get; set; }
    [MaxLength(200)]
    public string? Name { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [MaxLength(200)]
    public string? SecurityStamp { get; set; }
    [MaxLength(4000)]
    public string? SettingsJson { get; set; }
    [MaxLength(200)]
    public string? TotpSecret { get; set; }
    public bool TotpEnabled { get; set; }

    /// <summary>
    /// RFC 6238 time step of the last accepted TOTP code. A code is accepted only for a newer step, so an
    /// observed code cannot be replayed within its validity window. Null until the first code is accepted.
    /// </summary>
    public long? TotpLastUsedStep { get; set; }

    /// <summary>
    /// HMAC algorithm of the enrolled TOTP secret ("SHA1" for enrolments since authenticator apps were found to
    /// ignore the otpauth algorithm parameter). Null means a legacy enrolment, which used SHA256.
    /// </summary>
    [MaxLength(16)]
    public string? TotpAlgorithm { get; set; }
    public DateTimeOffset? LockedOutUntil { get; set; }

    /// <summary>
    /// Counter for failed login attempts (global across all tenants).
    /// </summary>
    public int FailedLoginAttempts { get; set; }

    /// <summary>
    /// Timestamp of the last failed login attempt.
    /// </summary>
    public DateTimeOffset? LastFailedLoginAt { get; set; }

    /// <summary>
    /// Timestamp when the password was last changed.
    /// </summary>
    public DateTimeOffset? PasswordUpdatedAt { get; set; }

    public ICollection<UserTenantMembership> TenantMemberships { get; set; } = new List<UserTenantMembership>();
}

/// <summary>
/// Single-use MFA recovery code of a global <see cref="UserAccount"/>. Only a SHA-256 hash of the high-entropy
/// code (bound to the account id) is stored; the plaintext is shown to the user once, when the codes are issued.
/// </summary>
public class UserAccountRecoveryCode
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    public Guid UserAccountId { get; set; }

    /// <summary>Lower-case hex SHA-256 of "{UserAccountId:N}:{normalized code}".</summary>
    [MaxLength(64)]
    public string CodeHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the code was redeemed; a used code is never accepted again.</summary>
    public DateTimeOffset? UsedAt { get; set; }
}

/// <summary>
/// Password reset token for global UserAccount password reset.
/// Tokens are single-use and expire after a configurable period.
/// </summary>
public class PasswordResetToken
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    /// <summary>
    /// The UserAccount this reset token belongs to.
    /// </summary>
    public Guid UserAccountId { get; set; }
    public UserAccount UserAccount { get; set; } = null!;

    /// <summary>
    /// The hashed token value (SHA256 of the raw token sent to user).
    /// </summary>
    [MaxLength(128)]
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// When this token was created.
    /// </summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// When this token expires.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>
    /// Whether this token has been used.
    /// </summary>
    public bool IsUsed { get; set; }

    /// <summary>
    /// When this token was used (if applicable).
    /// </summary>
    public DateTimeOffset? UsedAt { get; set; }

    /// <summary>
    /// IP address from which the reset was requested.
    /// </summary>
    [MaxLength(50)]
    public string? RequestedFromIp { get; set; }
}

public class UserTenantMembership
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    public Guid UserAccountId { get; set; }
    public UserAccount UserAccount { get; set; } = null!;

    public Guid TenantId { get; set; }
    public Tenant Tenant { get; set; } = null!;

    public Guid? DefaultRealmId { get; set; }
    public Realm? DefaultRealm { get; set; }

    [MaxLength(200)]
    public string? DisplayName { get; set; }
    public TenantMembershipStatus Status { get; set; } = TenantMembershipStatus.Active;
    public bool IsTenantAdmin { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }
    [MaxLength(2000)]
    public string? SettingsJson { get; set; }
}

public enum TenantMembershipStatus
{
    Active = 0,
    Suspended = 1,
    Pending = 2,
    Revoked = 3
}

public class TenantInvitation
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    public Guid TenantId { get; set; }
    public Tenant Tenant { get; set; } = null!;

    [MaxLength(256)]
    public string Email { get; set; } = string.Empty;

    [MaxLength(256)]
    public string NormalizedEmail { get; set; } = string.Empty;

    [MaxLength(128)]
    public string TokenHash { get; set; } = string.Empty;

    public TenantInvitationStatus Status { get; set; } = TenantInvitationStatus.Pending;

    public Guid? DefaultRealmId { get; set; }
    public Realm? DefaultRealm { get; set; }

    [MaxLength(200)]
    public string? DisplayName { get; set; }

    public bool IsTenantAdmin { get; set; }

    public Guid? InvitedByUserId { get; set; }

    [MaxLength(256)]
    public string? InvitedByUsername { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public Guid? AcceptedByUserAccountId { get; set; }
    public UserAccount? AcceptedByUserAccount { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? RevokedByUserId { get; set; }

    [MaxLength(500)]
    public string? RevocationReason { get; set; }

    [MaxLength(2000)]
    public string? SettingsJson { get; set; }
}

public enum TenantInvitationStatus
{
    Pending = 0,
    Accepted = 1,
    Revoked = 2,
    Expired = 3
}

public class TenantDomainClaim
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    public Guid TenantId { get; set; }
    public Tenant Tenant { get; set; } = null!;

    [MaxLength(253)]
    public string Domain { get; set; } = string.Empty;

    [MaxLength(253)]
    public string NormalizedDomain { get; set; } = string.Empty;

    public TenantDomainClaimStatus Status { get; set; } = TenantDomainClaimStatus.PendingVerification; // fail closed: only DNS (or an audited platform override) verifies

    public TenantDomainEnrollmentMode EnrollmentMode { get; set; } = TenantDomainEnrollmentMode.AutoJoin;

    [MaxLength(128)]
    public string? VerificationToken { get; set; }

    [MaxLength(300)]
    public string? VerificationDnsName { get; set; }

    [MaxLength(300)]
    public string? VerificationDnsValue { get; set; }

    public Guid? CreatedByUserId { get; set; }

    [MaxLength(256)]
    public string? CreatedByUsername { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? VerifiedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public Guid? RevokedByUserId { get; set; }

    [MaxLength(500)]
    public string? RevocationReason { get; set; }


    [MaxLength(2000)]
    public string? SettingsJson { get; set; }
}

public enum TenantDomainClaimStatus
{
    PendingVerification = 0,
    Verified = 1,
    Revoked = 2
}

public enum TenantDomainEnrollmentMode
{
    AutoJoin = 0,
    RequireInvitation = 1,
    Disabled = 2
}

public class User
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    /// <summary>
    /// The global account this per-tenant user belongs to. Authoritative when set; null only for legacy rows
    /// the backfill could not link unambiguously, which still fall back to username/email matching.
    /// </summary>
    public Guid? UserAccountId { get; set; }

    [MaxLength(200)]
    public string Username { get; set; } = string.Empty;

    // Password fields REMOVED - use UserAccount.PasswordHash for authentication
    // These columns will be dropped in the next migration

    [MaxLength(256)]
    public string? Email { get; set; }
    [MaxLength(256)]
    public string? NormalizedEmail { get; set; }
    public bool EmailVerified { get; set; }
    public DateTimeOffset? EmailVerifiedAt { get; set; }
    [MaxLength(200)]
    public string? Name { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public UserStatus Status { get; set; } = UserStatus.Active;
    public DateTimeOffset? DeactivatedAt { get; set; }
    // New: alternative emails
    public ICollection<UserAlternativeEmail> AlternativeEmails { get; set; } = new List<UserAlternativeEmail>();
    // MFA TOTP
    [MaxLength(200)]
    public string? TotpSecret { get; set; }
    public bool TotpEnabled { get; set; }

    // WebAuthn credentials
    public ICollection<WebAuthnCredential> WebAuthnCredentials { get; set; } = new List<WebAuthnCredential>();
}

/// <summary>
/// Lifecycle status of a per-tenant <see cref="User"/>. Deactivation keeps the row
/// (preserving referential integrity for tokens, consents, audit logs, assignments)
/// while blocking new logins and token refresh.
/// </summary>
public enum UserStatus
{
    Active = 0,
    Deactivated = 1
}

public class WebAuthnCredential
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    // User association
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;

    // WebAuthn credential data
    [MaxLength(256)]
    public string CredentialId { get; set; } = string.Empty; // Base64URL encoded credential ID
    [MaxLength(1024)]
    public string PublicKey { get; set; } = string.Empty; // Base64 encoded public key
    [MaxLength(100)]
    public string Type { get; set; } = "public-key"; // Credential type
    [MaxLength(100)]
    public string? AttestationType { get; set; } // Attestation type (none, self, indirect, direct)
    [MaxLength(256)]
    public string? AaguidBase64 { get; set; } // Authenticator AAGUID as Base64
    public uint SignatureCounter { get; set; } // Signature counter for replay protection
    [MaxLength(500)]
    public string? Transport { get; set; } // JSON array of transports (usb, nfc, ble, internal)

    // User-friendly metadata
    [MaxLength(200)]
    public string? FriendlyName { get; set; } // User-assigned name for the credential
    [MaxLength(100)]
    public string? DeviceType { get; set; } // Device type hint (security-key, platform, cross-platform)

    // Management
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }
    public bool IsActive { get; set; } = true;
}

public class Realm
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty; // slug, e.g., "admin"
    [MaxLength(200)]
    public string? DisplayName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool AllowUnconfirmedLogin { get; set; } = true;
}

public class Role
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Optional human-friendly label shown in the admin UI. The <see cref="Name"/> stays the
    /// policy-facing identifier; the display name is purely cosmetic.
    /// </summary>
    [MaxLength(200)]
    public string? DisplayName { get; set; }

    public Guid RealmId { get; set; }
    public bool IsActive { get; set; } = true;
}

public class Scope
{
    [Key]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty; // e.g., openid, profile, email, offline_access, roles

    // Multi-tenancy support: NULL for global scopes (e.g., openid, profile)
    public Guid? TenantId { get; set; }

    // IsGlobal = true for standard OAuth2/OIDC scopes that are shared across all tenants
    public bool IsGlobal { get; set; } = false;

    [MaxLength(200)]
    public string? Description { get; set; }
    public bool IsExposed { get; set; } = true;
}

public class Client
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    [MaxLength(200)]
    public string ClientId { get; set; } = string.Empty;
    public string? ClientName { get; set; }

    /// <summary>
    /// R10: how this client came to exist - one of <c>ClientRegistrationSources</c> ("dcr", "admin", "api",
    /// "import", "seed", "cli"). Null for clients created before the column existed and not attributable.
    /// </summary>
    [MaxLength(20)]
    public string? RegistrationSource { get; set; }
    public bool IsSystemClient { get; set; }
    /// <summary>ADR-0010: may obtain admin API tokens (aud urn:mrwho:admin-api, scope mrwho:admin). System clients only.</summary>
    public bool AllowAdminApi { get; set; }
    public bool RequirePkce { get; set; } = true;
    public bool RequireConsent { get; set; } = true;
    [MaxLength(500)]
    [Obsolete("Use ClientSecrets collection instead. Retained for backward compatibility during migration.")]
    public string? ClientSecretHash { get; set; } // null => public client
    public Guid RealmId { get; set; } // parent realm (now required)
    [MaxLength(2000)]
    public string? IntrospectionAudiencesJson { get; set; } // optional per-client allow-list
    // New: public keys for validating signed client artifacts (private_key_jwt, JAR)
    [MaxLength(8000)]
    public string? PublicJwksJson { get; set; }
    [MaxLength(2000)]
    public string? PublicJwksUri { get; set; }
    [MaxLength(50)]
    public string? TokenEndpointAuthMethod { get; set; }
    [MaxLength(1000)]
    public string? GrantTypesJson { get; set; }
    [MaxLength(1000)]
    public string? ResponseTypesJson { get; set; }
    [MaxLength(2000)]
    public string? ClientUri { get; set; }
    [MaxLength(2000)]
    public string? LogoUri { get; set; }
    [MaxLength(1000)]
    public string? Scope { get; set; }
    [MaxLength(2000)]
    public string? ContactsJson { get; set; }
    [MaxLength(2000)]
    public string? TosUri { get; set; }
    [MaxLength(2000)]
    public string? PolicyUri { get; set; }
    [MaxLength(200)]
    public string? SoftwareId { get; set; }
    [MaxLength(100)]
    public string? SoftwareVersion { get; set; }
    [MaxLength(20)]
    public string? ApplicationType { get; set; }

    // --- OIDC Response Security (Client Metadata) ---

    // OIDC Core: id_token_encrypted_response_alg / id_token_encrypted_response_enc
    // When configured, the OP returns an encrypted ID token (JWE) to this client.
    // OIDC Core: id_token_signed_response_alg
    // When configured, the client indicates its preferred ID token signing alg.
    // Note: this OP currently enforces tenant active signing alg.
    [MaxLength(50)]
    public string? IdTokenSignedResponseAlg { get; set; }

    // OIDC Core 6.3 / RFC 7591: request_object_signing_alg
    // The JWS alg the client registered for signing its Request Objects. When set, only request
    // objects signed with this alg are accepted for the client (enforced in RequestObjectValidator).
    [MaxLength(50)]
    public string? RequestObjectSigningAlg { get; set; }

    // RFC 7591: pre-registered request_uri values the client may use at the authorize endpoint
    // (RFC 9101 §5.5: the request object is fetched from an allow-listed request_uri).
    [MaxLength(4000)]
    public string? RequestUrisJson { get; set; }

    // OIDC Core 4 / RFC 7591: initiate_login_uri
    // Absolute HTTPS URI where a 3rd party may start a login for this client.
    [MaxLength(2000)]
    public string? InitiateLoginUri { get; set; }

    [MaxLength(50)]
    public string? IdTokenEncryptedResponseAlg { get; set; }

    [MaxLength(50)]
    public string? IdTokenEncryptedResponseEnc { get; set; }

    // OIDC Core: userinfo_signed_response_alg / userinfo_encrypted_response_alg / userinfo_encrypted_response_enc
    // When configured, the OP returns a JWT (JWS/JWE) from the UserInfo endpoint instead of JSON.
    [MaxLength(50)]
    public string? UserInfoSignedResponseAlg { get; set; }

    [MaxLength(50)]
    public string? UserInfoEncryptedResponseAlg { get; set; }

    [MaxLength(50)]
    public string? UserInfoEncryptedResponseEnc { get; set; }

    // JARM: authorization_signed_response_alg / authorization_encrypted_response_alg / authorization_encrypted_response_enc
    // When configured, the OP returns a JWT Secured Authorization Response (JARM) and may encrypt it.
    [MaxLength(50)]
    public string? AuthorizationSignedResponseAlg { get; set; }

    [MaxLength(50)]
    public string? AuthorizationEncryptedResponseAlg { get; set; }

    [MaxLength(50)]
    public string? AuthorizationEncryptedResponseEnc { get; set; }

    // New: policy knobs moved from appsettings to per-client storage
    public bool RequirePar { get; set; } = false;
    [MaxLength(2000)]
    public string? IntrospectionResponseFieldsJson { get; set; }
    [MaxLength(2000)]
    public string? IntrospectionMtlsThumbprintsJson { get; set; }

    // New: per-client redirect URI allow-lists
    [MaxLength(4000)]
    public string? AllowedLoginRedirectUrisJson { get; set; }
    [MaxLength(4000)]
    public string? AllowedLogoutRedirectUrisJson { get; set; }

    // New: OIDC subject identifiers
    [MaxLength(20)]
    public string SubjectType { get; set; } = OidcConstants.SubjectTypes.Public;
    [MaxLength(2000)]
    public string? SectorIdentifierUri { get; set; }

    // New: login methods configuration
    public bool AllowLocalLogin { get; set; } = true;
    public bool AllowExternalIdp { get; set; } = true;
    public bool AllowQrLogin { get; set; } = false;

    // New: UI style scheme key for login pages (null => default)
    [MaxLength(50)]
    public string? LoginStyleKey { get; set; }

    // New: M2M (client_credentials) policy
    // Per-client allow-list of audiences for CC tokens; if set, overrides global audiences.
    [MaxLength(2000)]
    public string? M2MAllowedAudiencesJson { get; set; }
    // Per-client access token lifetime for CC (seconds). Null or <=0 => default 900s.
    public int? M2MAccessTokenLifetimeSeconds { get; set; }
    // Allowed token endpoint auth methods for this client (CC):
    public bool AllowClientSecretBasic { get; set; } = true;
    public bool AllowClientSecretPost { get; set; } = true;
    public bool AllowPrivateKeyJwt { get; set; } = true;
    // Optional mTLS requirement for CC: list of allowed certificate thumbprints (case-insensitive). Empty => no mTLS required.
    [MaxLength(2000)]
    public string? M2MMtlsThumbprintsJson { get; set; }

    // New: external provisioning/linking policy
    public bool AllowExternalAutoProvision { get; set; } = false; // if false, external users must pre-exist or be linked
    public bool AllowExternalEmailLinking { get; set; } = false;   // allow linking by email when ExternalIdentity missing
    /// <summary>
    /// Dead setting: confirmation of e-mail based external-account linking is mandatory for every client and this
    /// flag is no longer read. The column is kept because dropping it is not safe for rolling deployments
    /// (older pods still map it); remove it in a later release once no running version references it.
    /// </summary>
    [Obsolete("No longer read: e-mail link confirmation is always required. Column retained for rolling-deploy safety.")]
    public bool RequireEmailLinkConfirmation { get; set; } = true;

    // New: Front-channel logout configuration
    [MaxLength(2000)]
    public string? FrontChannelLogoutUri { get; set; }
    public bool FrontChannelLogoutSessionRequired { get; set; } = true;

    /// <summary>
    /// Whether the refresh tokens this client received in an OP session end when the user signs out of the OP
    /// (F1). The safe default is true for every client; a client can opt out and keep refreshing after a
    /// sign-out. A security revocation (a credential change, an administrator, deactivation) always revokes the
    /// tokens, whatever this flag says.
    /// </summary>
    public bool RevokeRefreshOnLogout { get; set; } = true;

    // New: Back-channel logout configuration
    [MaxLength(2000)]
    public string? BackChannelLogoutUri { get; set; }
    public bool BackChannelLogoutSessionRequired { get; set; } = true;

    // New: OBO/Token Exchange policy (nullable => not enforced / defaults)
    public bool? OboEnabled { get; set; }
    [MaxLength(2000)]
    public string? OboAllowedSourceAudiencesJson { get; set; }
    [MaxLength(2000)]
    public string? OboAllowedTargetAudiencesJson { get; set; }
    [MaxLength(2000)]
    public string? OboAllowedScopesJson { get; set; }
    public int? OboMaxDelegationDepth { get; set; }
    public int? OboMaxLifetimeMinutes { get; set; }
    public OboDpopMode? OboDpopMode { get; set; }
    [MaxLength(2000)]
    public string? OboAllowedCallersJson { get; set; }

    // New: Auto-approval for new user registrations
    /// <summary>
    /// Controls whether new user registrations from this client are automatically approved.
    /// No = manual approval required (default), OnlyExternalIdp = auto-approve external IdP logins only, All = auto-approve all registrations.
    /// </summary>
    public AutoApprovalMode AutoApprovalMode { get; set; } = AutoApprovalMode.No;

    public bool AutoAssignNewUsersToClient { get; set; } = false;

    // Grant type policy (#3): off unless the client's grant types include the grant. Set them through
    // ClientProvisioning.ApplyGrantTypes/ApplyGrantFlags so GrantTypesJson and the flags stay in sync.
    public bool AllowClientCredentials { get; set; }
    public bool AllowDeviceAuthorization { get; set; }
    public bool AllowCiba { get; set; }

    // OIDC client metadata defaults (RFC 7591 / OIDC Core)
    // default_max_age: if set, applied when the authorize request does not supply max_age.
    public int? DefaultMaxAge { get; set; }
    // require_auth_time: when true, auth_time MUST be included in the ID token.
    public bool? RequireAuthTime { get; set; }
    // default_acr_values: space-separated ACR values used when the authorize request omits acr_values.
    [MaxLength(1000)]
    public string? DefaultAcrValuesJson { get; set; }

    // Navigation properties
    public List<ClientSecret> ClientSecrets { get; set; } = new();
}

public class PairwiseSubjectIdentifier
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }
    [MaxLength(255)]
    public string SectorIdentifier { get; set; } = string.Empty;

    // Random opaque sub (base64url)
    [MaxLength(200)]
    public string Subject { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class ClientSecret
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    public Guid ClientId { get; set; }          // FK to Client.Id
    public Client Client { get; set; } = null!; // Navigation property

    [MaxLength(500)]
    public string SecretHash { get; set; } = string.Empty; // PBKDF2 hash

    [MaxLength(100)]
    public string? Description { get; set; }    // User-friendly label ("Production secret Q4 2025")

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ActivatedAtUtc { get; set; }  // null => not yet active
    public DateTime? ExpiresAtUtc { get; set; }    // null => no expiry
    public DateTime? RevokedAtUtc { get; set; }    // null => not revoked

    public bool IsPrimary { get; set; } = false;   // Only one primary per client (recommended for new usage)

    // Audit fields
    [MaxLength(200)]
    public string? CreatedBy { get; set; }         // Username/subject who created
    [MaxLength(200)]
    public string? ActivatedBy { get; set; }
    [MaxLength(200)]
    public string? RevokedBy { get; set; }

    // Usage tracking (optional)
    public DateTime? LastUsedAtUtc { get; set; }
    public long UsageCount { get; set; } = 0;
}

public class ClientScope
{
    public Guid ClientId { get; set; }
    [MaxLength(100)]
    public string ScopeName { get; set; } = string.Empty;
}

public class UserAlternativeEmail
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    public Guid UserId { get; set; }
    [MaxLength(256)]
    public string Email { get; set; } = string.Empty;
    [MaxLength(256)]
    public string NormalizedEmail { get; set; } = string.Empty;
    public bool IsVerified { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
}

public static class EmailConfirmationPurposes
{
    public const string Primary = "primary";
    public const string Alternative = "alternative";
}

public class EmailConfirmation
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public Guid? UserAlternativeEmailId { get; set; }
    [MaxLength(256)]
    public string Email { get; set; } = string.Empty;
    [MaxLength(100)]
    public string TokenHash { get; set; } = string.Empty;
    [MaxLength(50)]
    public string Purpose { get; set; } = EmailConfirmationPurposes.Primary;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    [MaxLength(2000)]
    public string? MetadataJson { get; set; }
}

public class UserClientAssignment
{
    public Guid UserId { get; set; }
    public Guid ClientId { get; set; }
    public Guid RealmId { get; set; }
    public bool IsActive { get; set; } = true;
}

public class UserRoleAssignment
{
    public Guid UserId { get; set; }
    public Guid RoleId { get; set; }
    public Guid ClientId { get; set; }
    public Guid RealmId { get; set; }
    public bool IsActive { get; set; } = true;
}

public class UserRealmRoleAssignment
{
    public Guid UserId { get; set; }
    public Guid RoleId { get; set; }
    public Guid RealmId { get; set; }
    public bool IsActive { get; set; } = true;
}

public class UserClientRoleAssignment
{
    public Guid UserId { get; set; }
    public Guid RoleId { get; set; }
    public Guid ClientId { get; set; }
    public bool IsActive { get; set; } = true;
}

public class SigningKey
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy: nullable for backward compat, but should always be set in multi-tenant mode
    public Guid? TenantId { get; set; }

    public string Kid { get; set; } = string.Empty;
    // JWK "use". Typically: "sig" (signing) or "enc" (encryption)
    public string Use { get; set; } = "sig";
    public string Alg { get; set; } = "RS256";
    public string JwkJson { get; set; } = string.Empty; // private JWK material
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RetiredAt { get; set; }
}

public class AuthorizationCode
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    [MaxLength(200)]
    public string Code { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty; // public client id string
    public Guid UserId { get; set; }
    public string RedirectUri { get; set; } = string.Empty;
    public string ScopesJson { get; set; } = "[]";
    public string? Nonce { get; set; }
    [MaxLength(2000)]
    public string? Resource { get; set; }
    public DateTimeOffset? AuthTime { get; set; }
    public string? ClaimsJson { get; set; }
    // RFC 9396 Rich Authorization Requests: persisted authorization_details JSON array
    public string? AuthorizationDetailsJson { get; set; }
    public string? CodeChallenge { get; set; }
    [MaxLength(10)]
    public string? CodeChallengeMethod { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public bool Consumed { get; set; }

    // Login context captured at /authorize and propagated into the ID token at /token. Persisted on the
    // row (not in process memory) so the exchange is correct on any replica and across restarts.
    [MaxLength(64)]
    public string? Sid { get; set; }
    [MaxLength(200)]
    public string? UpstreamIdp { get; set; }
    [MaxLength(200)]
    public string? UpstreamAcr { get; set; }
    [MaxLength(200)]
    public string? UpstreamAmr { get; set; } // space-delimited
    [MaxLength(4000)]
    public string? MappedClaimsJson { get; set; }
}

public class Consent
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string ScopesJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
}

public class Token
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    [MaxLength(20)]
    public string Type { get; set; } = "refresh"; // refresh | access (opaque)
    [MaxLength(200)]
    public string TokenHash { get; set; } = string.Empty; // SHA-256 of token
    public Guid UserId { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string ScopesJson { get; set; } = "[]";
    [MaxLength(200)]
    public string? Audience { get; set; } // for opaque access tokens
    [MaxLength(64)]
    public string? Jti { get; set; }
    // DPoP key binding (RFC 9449): the JWK SHA-256 thumbprint, reported as cnf.jkt.
    [MaxLength(200)]
    public string? CnfJkt { get; set; }
    // Certificate binding (RFC 8705): the client certificate SHA-256 thumbprint, reported as cnf["x5t#S256"].
    [MaxLength(100)]
    public string? CnfX5tS256 { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    // Rotation lineage: on a rotated refresh token this holds the PARENT (previous) token id.
    public Guid? ReplacedById { get; set; }
    /// <summary>
    /// The grant ("refresh token family") this row belongs to. A refresh token issued by a grant starts the family
    /// (FamilyId = its own Id); rotation copies it to the child; access tokens issued together with a refresh token
    /// carry the same value. Reuse detection and RFC 7009 revocation revoke by this column in one statement, so a
    /// token is part of its family from the moment it is inserted. NULL for rows written before the column existed
    /// that could not be backfilled, and for access tokens issued without a refresh token.
    /// </summary>
    public Guid? FamilyId { get; set; }
    /// <summary>
    /// The OP session (F1) the row was issued in. A refresh token carries the id of the session that produced it,
    /// so ending the session ends the token. NULL for the rows written before the column existed, for the
    /// client-credentials grant (no session, no user) and for the access tokens issued without a refresh token.
    /// </summary>
    public Guid? SessionId { get; set; }
    // OBO tracking (for opaque access tokens)
    public string? ActJson { get; set; }
    public int DelegationDepth { get; set; } = 0;
    // Session metadata (Phase 5B Feature 3)
    [MaxLength(100)]
    public string? IpAddress { get; set; }
    [MaxLength(500)]
    public string? UserAgent { get; set; }
}

[Microsoft.EntityFrameworkCore.Index(nameof(RevocationAudit.TokenHash), nameof(RevocationAudit.ClientId))]
public class RevocationAudit
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    [Required]
    public string ClientId { get; set; } = string.Empty;
    [MaxLength(200)]
    public string TokenHash { get; set; } = string.Empty;
    [MaxLength(20)]
    public string? TokenType { get; set; }
    [MaxLength(100)]
    public string? IpAddress { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class PushedAuthorizationRequest
{
    public Guid Id { get; set; } = GuidHelper.NewId(); // opaque identifier

    // Multi-tenancy
    public Guid TenantId { get; set; }

    [MaxLength(512)]
    public string? RequestUri { get; set; } // optional absolute request URI returned to client
    public string ClientId { get; set; } = string.Empty;
    public string RequestJson { get; set; } = string.Empty; // serialized AuthorizeRequest
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public bool Consumed { get; set; }
}

/// <summary>
/// Device Authorization Grant (RFC 8628) flow state.
/// Tracks pending device authorization requests.
/// </summary>
public enum DeviceCodeStatus
{
    /// <summary>Authorization pending - user has not yet completed verification</summary>
    Pending = 0,
    /// <summary>User has authorized the device</summary>
    Authorized = 1,
    /// <summary>User has denied the device authorization</summary>
    Denied = 2,
    /// <summary>The device code has expired</summary>
    Expired = 3
}

/// <summary>
/// Entity representing a Device Authorization Grant (RFC 8628) request.
/// </summary>
public class DeviceCodeEntry
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    /// <summary>
    /// The device_code returned to the client device for polling. M-Plain: new rows store only
    /// <see cref="DeviceCodeHash"/>; rows written before that change keep the code itself until they expire.
    /// </summary>
    [MaxLength(200)]
    public string? DeviceCode { get; set; }

    /// <summary>The lookup value of the device_code ("sha256:v1:" + hex). The device_code has 256 bits of entropy.</summary>
    [MaxLength(200)]
    public string? DeviceCodeHash { get; set; }

    /// <summary>
    /// The user_code displayed to the user for verification. M-Plain: new rows store only
    /// <see cref="UserCodeProtected"/>; rows written before that change keep the code itself until they expire.
    /// </summary>
    [MaxLength(20)]
    public string? UserCode { get; set; }

    /// <summary>
    /// The stored user_code: either the keyed hash ("hmac:v1:" + hex, when <c>Security:LookupHashKey</c> is
    /// configured) or the reversibly protected code ("dp:v1:" + ...).
    /// </summary>
    [MaxLength(200)]
    public string? UserCodeProtected { get; set; }

    /// <summary>The client_id that initiated the device authorization request.</summary>
    [MaxLength(200)]
    public string ClientId { get; set; } = string.Empty;

    /// <summary>JSON array of requested scopes.</summary>
    public string ScopesJson { get; set; } = "[]";

    /// <summary>Optional resource (RFC 8707) or audience for the token.</summary>
    [MaxLength(2000)]
    public string? Resource { get; set; }

    /// <summary>Current authorization status.</summary>
    public DeviceCodeStatus Status { get; set; } = DeviceCodeStatus.Pending;

    /// <summary>User ID if the user has authorized the request.</summary>
    public Guid? UserId { get; set; }

    /// <summary>When the device code was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the device code expires (device_code lifetime).</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Minimum polling interval in seconds (used for slow_down response).</summary>
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>Last time the client polled for this device code (for slow_down enforcement).</summary>
    public DateTimeOffset? LastPolledAt { get; set; }

    /// <summary>IP address of the requesting device (for audit/diagnostics).</summary>
    [MaxLength(100)]
    public string? DeviceIpAddress { get; set; }

    /// <summary>
    /// The OP session (F1) that approved the device. The device client is registered in that session, and the
    /// refresh token the device flow issues is bound to it. NULL when the approval happened in a browser that
    /// had no session (the legacy path).
    /// </summary>
    public Guid? SessionId { get; set; }

    /// <summary>User agent of the requesting device (for audit/diagnostics).</summary>
    [MaxLength(500)]
    public string? DeviceUserAgent { get; set; }
}

public class Registration
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    [MaxLength(256)]
    public string Email { get; set; } = string.Empty; // mandatory
    [MaxLength(256)]
    public string NormalizedEmail { get; set; } = string.Empty;
    [MaxLength(100)]
    public string? FirstName { get; set; }
    [MaxLength(100)]
    public string? LastName { get; set; }
    public Guid? ClientId { get; set; }
    [MaxLength(500)]
    public string? PasswordHash { get; set; }
    // pending | approved | rejected
    [MaxLength(20)]
    public string State { get; set; } = "pending";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ApprovedAt { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public DateTimeOffset? RejectedAt { get; set; }
    public Guid? RejectedByUserId { get; set; }

    // New: Tenant creation fields for anonymous tenant admin registration
    public bool IsTenantAdmin { get; set; } = false;
    public bool IsPlatformRegistration { get; set; } = false;
    [MaxLength(100)]
    public string? TenantSlug { get; set; }
    [MaxLength(200)]
    public string? TenantName { get; set; }
    [MaxLength(500)]
    public string? TenantDescription { get; set; }
}

// New: IdP chaining entities
public enum IdentityProviderType
{
    Oidc = 0,
    Saml = 1
}

public enum IdentityProviderLogoStorageType
{
    None = 0,
    Database = 1,
    ExternalUrl = 2
}

public class IdentityProvider
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid? TenantId { get; set; }

    [MaxLength(150)]
    public string Name { get; set; } = string.Empty; // unique key
    [MaxLength(200)]
    public string? DisplayName { get; set; }
    public IdentityProviderType Type { get; set; } = IdentityProviderType.Oidc;

    /// <summary>
    /// The well-known provider template used to create this IdP, or null for custom configuration.
    /// </summary>
    public IdentityProviders.WellKnownProviderTemplate? ProviderTemplate { get; set; }

    public bool Enabled { get; set; } = true;
    public bool IsDefault { get; set; } = false;
    /// <summary>
    /// When true, this IdP appears on the public sign-in and registration entry points for the default tenant,
    /// allowing users to start external sign-in or registration from those pages.
    /// Only applicable for IdPs in the default tenant.
    /// </summary>
    public bool AllowRegistration { get; set; } = false;

    public IdentityProviderLogoStorageType LogoStorageType { get; set; } = IdentityProviderLogoStorageType.None;

    [MaxLength(2000)]
    public string? LogoUrl { get; set; }

    /// <summary>
    /// Logo image data stored in database (alternative to LogoUrl).
    /// </summary>
    public byte[]? LogoData { get; set; }

    /// <summary>
    /// Content type of the logo image (e.g., "image/png", "image/svg+xml").
    /// </summary>
    [MaxLength(100)]
    public string? LogoContentType { get; set; }

    /// <summary>
    /// Returns true if the provider has a logo stored in the database or a URL.
    /// </summary>
    public bool HasLogo => LogoStorageType switch
    {
        IdentityProviderLogoStorageType.Database => LogoData != null,
        IdentityProviderLogoStorageType.ExternalUrl => !string.IsNullOrEmpty(LogoUrl),
        _ => false
    };

    public int SortOrder { get; set; } = 0;
    [MaxLength(8000)]
    public string? ConfigJson { get; set; } // provider-specific config (OIDC now)

    /// <summary>
    /// Provider-specific configuration as JSON (for well-known providers like Apple, GitHub, etc.).
    /// </summary>
    [MaxLength(8000)]
    public string? ProviderSpecificConfigJson { get; set; }

    /// <summary>
    /// Optional background color for the login button (e.g., "#0078d4").
    /// </summary>
    [MaxLength(20)]
    public string? ButtonBackgroundColor { get; set; }

    /// <summary>
    /// Optional text color for the login button (e.g., "#ffffff").
    /// </summary>
    [MaxLength(20)]
    public string? ButtonTextColor { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class ClientIdentityProvider
{
    public Guid ClientId { get; set; }
    public Guid IdentityProviderId { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsDefaultForClient { get; set; } = false;
    public bool AutoRedirectIfSingle { get; set; } = false;
    [MaxLength(100)]
    public string? RequiredAcr { get; set; }
    public int Order { get; set; } = 0;
}

public class IdentityProviderClaimMapping
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    public Guid IdentityProviderId { get; set; }
    [MaxLength(200)]
    public string ExternalClaim { get; set; } = string.Empty;
    [MaxLength(200)]
    public string LocalClaim { get; set; } = string.Empty;
    [MaxLength(200)]
    public string? Transform { get; set; }
    public int Order { get; set; } = 0;
}

public enum IdentityProviderKeyPurpose
{
    Signing = 0,
    Encryption = 1
}

public class IdentityProviderKey
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    public Guid IdentityProviderId { get; set; }
    public IdentityProviderKeyPurpose Purpose { get; set; } = IdentityProviderKeyPurpose.Signing;
    [MaxLength(8000)]
    public string Jwk { get; set; } = string.Empty;
    [MaxLength(20)]
    public string Alg { get; set; } = "RS256";
    public bool Active { get; set; } = true;
    // New: whether this active key is eligible for public JWKS publication (provider JWKS endpoint)
    public bool Publishable { get; set; } = false;
    [MaxLength(200)]
    public string? Kid { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAt { get; set; }
}

public class ClientJwksHistory
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    public Guid ClientId { get; set; }
    [MaxLength(8000)]
    public string JwksJson { get; set; } = string.Empty;
    [MaxLength(50)]
    public string? Source { get; set; } // e.g., fetch|manual|restore
    [MaxLength(64)]
    public string? Hash { get; set; } // SHA-256 hex of compacted JSON
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

// OBO policy DPoP bridging modes
public enum OboDpopMode
{
    Deny = 0,
    RequireSameJkt = 1,
    AllowSameJktOnly = 2
}

public class ExternalIdentity
{
    public Guid Id { get; set; } = GuidHelper.NewId();
    [MaxLength(2000)] public string Issuer { get; set; } = string.Empty; // upstream iss
    [MaxLength(400)] public string Subject { get; set; } = string.Empty; // upstream sub
    public Guid UserId { get; set; }
    [MaxLength(150)] public string? ProviderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
    [MaxLength(4000)] public string? ClaimsJson { get; set; }
}

// New: Outbox entity for back-channel logout delivery
public class BackchannelLogoutNotification
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    public Guid ClientDbId { get; set; } // link to Clients table
    public string ClientId { get; set; } = string.Empty; // stable client_id string
    [MaxLength(2000)] public string TargetUri { get; set; } = string.Empty;
    [MaxLength(8000)] public string LogoutToken { get; set; } = string.Empty; // compact JWT
    [MaxLength(64)] public string? Sid { get; set; }
    [MaxLength(200)] public string? Sub { get; set; }
    // pending | in_progress | succeeded | failed | dead_letter
    [MaxLength(20)] public string Status { get; set; } = "pending";
    public int AttemptCount { get; set; } = 0;
    public int MaxAttempts { get; set; } = 5;
    public int? LastHttpStatus { get; set; }
    [MaxLength(1000)] public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
}

// New: Opaque logout redirect reference entity
public class LogoutRedirectReference
{
    [Key]
    [MaxLength(64)]
    public string Id { get; set; } = string.Empty; // random base64url (>=96 bits entropy)
    [MaxLength(200)] public string ClientId { get; set; } = string.Empty; // client that initiated logout
    [MaxLength(2000)] public string RedirectUri { get; set; } = string.Empty; // validated original post_logout_redirect_uri
    [MaxLength(400)] public string? State { get; set; } // optional state to echo back
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddMinutes(5);
    public bool Used { get; set; } = false; // single-use guard
}

// New: Server-side OP session (F1). The id is the `sid` that the ID token and the logout token carry, so it
// stays stable for the whole session and across replicas.
public class OpSession
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    /// <summary>The per-tenant user the session belongs to.</summary>
    public Guid UserId { get; set; }

    /// <summary>The account the session belongs to (the home tenant of the user).</summary>
    public Guid? UserAccountId { get; set; }

    /// <summary>When the user authenticated.</summary>
    public DateTimeOffset AuthTime { get; set; }

    /// <summary>When the session was last used; the idle timeout counts from here.</summary>
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>When the session ends, whatever happens (the absolute timeout).</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>When the session ends because it was not used (the idle timeout).</summary>
    public DateTimeOffset IdleExpiresAt { get; set; }

    [MaxLength(100)]
    public string? Acr { get; set; }

    [MaxLength(200)]
    public string? AmrJson { get; set; }

    [MaxLength(100)]
    public string? UpstreamIdp { get; set; }

    /// <summary>The hash of the IP address the session was created from (never the address itself).</summary>
    [MaxLength(64)]
    public string? IpHash { get; set; }

    [MaxLength(500)]
    public string? UserAgent { get; set; }

    /// <summary>When the session was revoked (a sign-out, a password change, an administrator).</summary>
    public DateTimeOffset? RevokedAt { get; set; }

    [MaxLength(200)]
    public string? RevokedReason { get; set; }

    /// <summary>
    /// True when the revocation was the user's sign-out. A client that opted out of
    /// <see cref="Client.RevokeRefreshOnLogout"/> may keep refreshing its token after that revocation; every
    /// other revocation (a credential change, an administrator, deactivation, expiry) ends the token.
    /// </summary>
    public bool RevokedByLogout { get; set; }
}

/// <summary>
/// The relying parties that received a token in an OP session. It drives the targeted front- and back-channel
/// logout (F1): only the applications that took part in the session are notified.
/// </summary>
public class OpSessionClient
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    public Guid SessionId { get; set; }

    [MaxLength(200)]
    public string ClientId { get; set; } = string.Empty;

    public DateTimeOffset FirstSeenAt { get; set; }
}

// New: QR code login session entity
public class QrLoginSession
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    /// <summary>
    /// The session token in plaintext. M-Plain: the token is a credential that travels in the QR code, so new rows
    /// store only <see cref="SessionTokenHash"/> and leave this null. Rows written before that change keep their
    /// token until they expire (they are short-lived and removed by the cleanup service).
    /// </summary>
    [MaxLength(128)]
    public string? SessionToken { get; set; }
    /// <summary>SHA-256 (hex) of the session token; the lookup key for every QR session read.</summary>
    [MaxLength(64)]
    public string? SessionTokenHash { get; set; }
    [MaxLength(200)]
    public string ClientId { get; set; } = string.Empty;
    [MaxLength(2000)]
    public string ReturnUrl { get; set; } = string.Empty;
    [MaxLength(128)]
    public string CodeChallenge { get; set; } = string.Empty;
    [MaxLength(10)]
    public string CodeChallengeMethod { get; set; } = "S256";
    [MaxLength(1000)]
    public string State { get; set; } = string.Empty;
    [MaxLength(200)]
    public string? Nonce { get; set; }
    [MaxLength(1000)]
    public string Scope { get; set; } = string.Empty;
    public QrSessionStatus Status { get; set; } = QrSessionStatus.Pending;
    public Guid? UserId { get; set; }
    [MaxLength(200)]
    public string? AuthorizationCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ScannedAt { get; set; }
    public DateTimeOffset? AuthenticatedAt { get; set; }
    [MaxLength(500)]
    public string? MobileUserAgent { get; set; }
    [MaxLength(100)]
    public string? MobileIpAddress { get; set; }

    // H9: browser binding and initiator context. Nullable so the column add is safe for a rolling deploy;
    // a session without InitiatorSecretHash/MatchCode is refused by the status, complete and confirm paths.
    /// <summary>SHA-256 (hex) of the random secret held in the initiating browser's __Host- cookie.</summary>
    [MaxLength(64)]
    public string? InitiatorSecretHash { get; set; }
    /// <summary>Number shown on the initiating screen that the confirming user must type on the phone.</summary>
    [MaxLength(8)]
    public string? MatchCode { get; set; }
    [MaxLength(100)]
    public string? InitiatorIpAddress { get; set; }
    [MaxLength(500)]
    public string? InitiatorUserAgent { get; set; }
}

// New: Dynamic client registration token (RFC 7592)
public class DynamicRegistrationToken
{
    [Key]
    [MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    [MaxLength(200)]
    public string ClientId { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 hash of the registration_access_token (stored securely, not plaintext)
    /// </summary>
    [MaxLength(256)]
    public string TokenHash { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? ExpiresAt { get; set; }
}

/// <summary>
/// Status of a CIBA (Client Initiated Backchannel Authentication) request.
/// </summary>
public enum CibaRequestStatus
{
    Pending = 0,
    Authorized = 1,
    Denied = 2,
    Expired = 3
}

/// <summary>
/// Entity representing a CIBA (Client Initiated Backchannel Authentication) request.
/// Per OpenID Connect CIBA Core 1.0 specification.
/// </summary>
[Microsoft.EntityFrameworkCore.Index(nameof(AuthReqId), IsUnique = true)]
public class CibaAuthenticationRequest
{
    public Guid Id { get; set; } = GuidHelper.NewId();

    // Multi-tenancy
    public Guid TenantId { get; set; }

    /// <summary>The auth_req_id returned to the client for polling/callback.</summary>
    [MaxLength(200)]
    public string AuthReqId { get; set; } = string.Empty;

    /// <summary>The client_id that initiated the CIBA request.</summary>
    [MaxLength(200)]
    public string ClientId { get; set; } = string.Empty;

    /// <summary>User identifier hint (login_hint, login_hint_token, or id_token_hint resolved subject).</summary>
    [MaxLength(500)]
    public string? UserIdentifierHint { get; set; }

    /// <summary>The type of hint provided: login_hint, login_hint_token, id_token_hint.</summary>
    [MaxLength(50)]
    public string? HintType { get; set; }

    /// <summary>JSON array of requested scopes.</summary>
    public string ScopesJson { get; set; } = "[]";

    /// <summary>Optional binding_message displayed to user during authentication.</summary>
    [MaxLength(200)]
    public string? BindingMessage { get; set; }

    /// <summary>Optional user_code for user verification (when backchannel_user_code_parameter_supported=true).</summary>
    [MaxLength(20)]
    public string? UserCode { get; set; }

    /// <summary>Optional ACR values requested by the client.</summary>
    [MaxLength(500)]
    public string? AcrValues { get; set; }

    /// <summary>Client notification token for ping mode callback (client-provided).</summary>
    [MaxLength(1024)]
    public string? ClientNotificationToken { get; set; }

    /// <summary>Optional resource (RFC 8707) or audience for the token.</summary>
    [MaxLength(2000)]
    public string? Resource { get; set; }

    /// <summary>Current authorization status.</summary>
    public CibaRequestStatus Status { get; set; } = CibaRequestStatus.Pending;

    /// <summary>User ID if the user has authorized the request.</summary>
    public Guid? UserId { get; set; }

    /// <summary>When the CIBA request was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the auth_req_id expires.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Minimum polling interval in seconds (for poll mode).</summary>
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>Last time the client polled for this request (for slow_down enforcement in poll mode).</summary>
    public DateTimeOffset? LastPolledAt { get; set; }

    /// <summary>Whether ping notification was sent (for ping mode).</summary>
    public bool PingNotificationSent { get; set; } = false;

    /// <summary>IP address of the requesting client (for audit/diagnostics).</summary>
    [MaxLength(100)]
    public string? ClientIpAddress { get; set; }

    /// <summary>
    /// The OP session (F1) that approved the request. The CIBA client is registered in that session, and the
    /// refresh token the CIBA grant issues is bound to it. NULL when the approval happened in a browser that
    /// had no session (the legacy path).
    /// </summary>
    public Guid? SessionId { get; set; }

    /// <summary>Requested expires_in from the client (optional).</summary>
    public int? RequestedExpiresIn { get; set; }
}

/// <summary>
/// A single key/value entry of the DB-backed distributed state store. Rows carry an absolute
/// expiry and are deleted by the store's cleanup worker once they expire.
/// <para>
/// This entity is deliberately NOT tenant-scoped: the store is host infrastructure shared by
/// every tenant, and callers include their own tenant/context qualifier in the key.
/// </para>
/// </summary>
public class DistributedStateEntry
{
    public const int MaxKeyLength = 512;

    /// <summary>Fully qualified key, including the caller's logical prefix.</summary>
    [MaxLength(MaxKeyLength)]
    public string Key { get; set; } = string.Empty;

    /// <summary>Entry payload. Text is used for both strings and Base64-encoded cache bytes.</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>Absolute expiry (UTC). An expired row is logically absent even before it is deleted.</summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>Creation time (UTC), for diagnostics and cleanup ordering.</summary>
    public DateTime CreatedAtUtc { get; set; }
}
