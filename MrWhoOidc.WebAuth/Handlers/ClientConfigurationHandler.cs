using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.SubjectIdentifiers;
using MrWhoOidc.Auth.Settings;
using MrWhoOidc.WebAuth.Extensions;
using MrWhoOidc.WebAuth.Models.DynamicRegistration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MrWhoOidc.WebAuth.Handlers;

/// <summary>
/// RFC 7592 - OAuth 2.0 Dynamic Client Registration Management Protocol
/// Handles GET, PUT, DELETE on /register/{client_id} for client configuration management.
/// </summary>
public interface IClientConfigurationHandler
{
    /// <summary>
    /// GET /register/{client_id} - Read client configuration
    /// </summary>
    Task<IResult> GetClientAsync(HttpContext http, string clientId);

    /// <summary>
    /// PUT /register/{client_id} - Update client configuration
    /// </summary>
    Task<IResult> UpdateClientAsync(HttpContext http, string clientId);

    /// <summary>
    /// DELETE /register/{client_id} - Delete client registration
    /// </summary>
    Task<IResult> DeleteClientAsync(HttpContext http, string clientId);
}

public sealed class ClientConfigurationHandler(
    AuthDbContext db,
    ITenantAccessor tenantAccessor,
    IOptions<AuthOptions> authOptions,
    IPlatformSettingsService platformSettingsService,
    IHttpClientFactory httpClientFactory,
    IClientStore clientStore,
    ILogger<ClientConfigurationHandler> logger) : IClientConfigurationHandler
{
    private readonly AuthOptions _authOptions = authOptions.Value;

    public async Task<IResult> GetClientAsync(HttpContext http, string clientId)
    {
        // Check feature flags
        var featureError = await CheckFeatureFlagsAsync("GET", http.RequestAborted).ConfigureAwait(false);
        if (featureError != null) return featureError;

        var (client, error) = await ValidateAccessAndGetClientAsync(http, clientId);
        if (error != null) return error;
        if (client == null) return Results.NotFound();

        // Build response with current client metadata
        var response = BuildClientResponse(client, http);
        return Results.Json(response, RegistrationHandler.ClientResponseJsonOptions, statusCode: 200);
    }

    public async Task<IResult> UpdateClientAsync(HttpContext http, string clientId)
    {
        // Check feature flags
        var featureError = await CheckFeatureFlagsAsync("PUT", http.RequestAborted).ConfigureAwait(false);
        if (featureError != null) return featureError;

        var (client, error) = await ValidateAccessAndGetClientAsync(http, clientId);
        if (error != null) return error;
        if (client == null) return Results.NotFound();

        // Parse updated metadata
        ClientRegistrationRequest? request;
        try
        {
            request = await http.Request.ReadFromJsonAsync<ClientRegistrationRequest>();
            if (request == null)
            {
                return Results.Json(
                    new { error = "invalid_request", error_description = "Request body is required" },
                    statusCode: 400);
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "PUT /register/{ClientId} invalid JSON", clientId);
            return Results.Json(
                new { error = "invalid_request", error_description = "Invalid JSON in request body" },
                statusCode: 400);
        }

        // Validate redirect_uris (required)
        if (request.RedirectUris == null || request.RedirectUris.Count == 0)
        {
            return Results.Json(
                new { error = "invalid_redirect_uri", error_description = "At least one redirect_uri is required" },
                statusCode: 400);
        }

        foreach (var uri in request.RedirectUris)
        {
            var redirectError = DynamicClientMetadataValidator.ValidateRedirectUri(uri);
            if (redirectError != null)
            {
                return Results.Json(
                    new { error = "invalid_redirect_uri", error_description = redirectError },
                    statusCode: 400);
            }
        }

        foreach (var uri in request.PostLogoutRedirectUris ?? [])
        {
            var logoutRedirectError = DynamicClientMetadataValidator.ValidateRedirectUri(uri, "post_logout_redirect_uri");
            if (logoutRedirectError != null)
            {
                return Results.Json(
                    new { error = "invalid_client_metadata", error_description = logoutRedirectError },
                    statusCode: 400);
            }
        }

        // RFC 7592 §2.2: the PUT body replaces the client metadata; omitted fields take the same
        // defaults as at registration instead of keeping their previous values.
        var grantTypes = request.GrantTypes ?? new List<string> { "authorization_code" };
        var platformSettings = await platformSettingsService.GetSettingsAsync().ConfigureAwait(false);
        var supportedGrantTypes = RegistrationHandler.BuildSupportedGrantTypes(
            _authOptions,
            platformSettings.EnableTokenExchange ?? _authOptions.EnableTokenExchange);
        foreach (var grantType in grantTypes)
        {
            if (!supportedGrantTypes.Contains(grantType))
            {
                return Results.Json(
                    new { error = "invalid_client_metadata", error_description = $"Unsupported grant_type: {grantType}" },
                    statusCode: 400);
            }
        }

        var responseTypes = request.ResponseTypes ?? new List<string> { "code" };
        responseTypes = responseTypes
            .Where(rt => !string.IsNullOrWhiteSpace(rt))
            .Select(RegistrationHandler.NormalizeResponseType)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var responseType in responseTypes)
        {
            if (!RegistrationHandler.SupportedResponseTypes.Contains(responseType))
            {
                return Results.Json(
                    new { error = "invalid_client_metadata", error_description = $"Unsupported response_type: {responseType}" },
                    statusCode: 400);
            }
        }

        // Keep response_type ↔ grant_type pairings consistent on update, exactly as at registration.
        if (responseTypes.Any(RegistrationHandler.IsImplicitResponseType) && !grantTypes.Contains(OAuthConstants.GrantTypes.Implicit))
        {
            grantTypes = [.. grantTypes, OAuthConstants.GrantTypes.Implicit];
        }

        var authMethod = request.TokenEndpointAuthMethod ?? "client_secret_basic";
        if (!RegistrationHandler.SupportedAuthMethods.Contains(authMethod))
        {
            return Results.Json(
                new { error = "invalid_client_metadata", error_description = $"Unsupported token_endpoint_auth_method: {authMethod}" },
                statusCode: 400);
        }

        var appType = request.ApplicationType ?? "web";
        if (!string.Equals(appType, "web", StringComparison.Ordinal) && !string.Equals(appType, "native", StringComparison.Ordinal))
        {
            return Results.Json(
                new { error = "invalid_client_metadata", error_description = "application_type must be 'web' or 'native'" },
                statusCode: 400);
        }

        var subjectType = request.SubjectType;
        if (!string.IsNullOrEmpty(subjectType)
            && !string.Equals(subjectType, "public", StringComparison.Ordinal)
            && !string.Equals(subjectType, "pairwise", StringComparison.Ordinal))
        {
            return Results.Json(
                new { error = "invalid_client_metadata", error_description = "subject_type must be 'public' or 'pairwise'" },
                statusCode: 400);
        }

        // For pairwise clients, validate sector_identifier_uri (HTTPS + redirect URI containment check)
        var effectiveSectorUri = request.SectorIdentifierUri;
        if (string.Equals(subjectType, "pairwise", StringComparison.Ordinal) && !string.IsNullOrEmpty(effectiveSectorUri))
        {
            if (!Uri.TryCreate(effectiveSectorUri, UriKind.Absolute, out var sectorUri) ||
                !string.Equals(sectorUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(
                    new { error = "invalid_client_metadata", error_description = "sector_identifier_uri must be an HTTPS URI" },
                    statusCode: 400);
            }

            try
            {
                var httpClient = httpClientFactory.CreateClient(MrWhoOidc.Auth.Services.SubjectIdentifiers.SectorIdentifierResolver.SafeHttpClientName);
                await SectorIdentifierUriValidator.ValidateAsync(
                    sectorUri,
                    request.RedirectUris,
                    httpClient,
                    http.RequestAborted).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "PUT /register/{ClientId} sector_identifier_uri validation failed", clientId);
                return Results.Json(
                    new { error = "invalid_client_metadata", error_description = ex.Message },
                    statusCode: 400);
            }
        }

        // Update client metadata
        // Reject unsupported metadata fields (same contract as POST /register)
        if (!string.IsNullOrEmpty(request.SoftwareStatement))
            return Results.Json(new { error = "invalid_client_metadata", error_description = "software_statement is not supported" }, statusCode: 400);
        var requestObjectSigningAlgError = DynamicClientMetadataValidator.ValidateRequestObjectSigningAlg(
            request.RequestObjectSigningAlg,
            RegistrationHandler.BuildSupportedRequestObjectSigningAlgorithms(_authOptions));
        if (requestObjectSigningAlgError != null)
            return Results.Json(new { error = "invalid_client_metadata", error_description = requestObjectSigningAlgError }, statusCode: 400);
        if (!string.IsNullOrEmpty(request.RequestObjectEncryptionAlg))
            return Results.Json(new { error = "invalid_client_metadata", error_description = "request_object_encryption_alg is not supported" }, statusCode: 400);
        if (!string.IsNullOrEmpty(request.RequestObjectEncryptionEnc))
            return Results.Json(new { error = "invalid_client_metadata", error_description = "request_object_encryption_enc is not supported" }, statusCode: 400);
        var initiateLoginUriError = DynamicClientMetadataValidator.ValidateInitiateLoginUri(request.InitiateLoginUri);
        if (initiateLoginUriError != null)
            return Results.Json(new { error = "invalid_client_metadata", error_description = initiateLoginUriError }, statusCode: 400);
        if (request.RequestUris is { Count: > 0 })
        {
            foreach (var requestUri in request.RequestUris)
            {
                var requestUriError = DynamicClientMetadataValidator.ValidateRequestUri(requestUri);
                if (requestUriError != null)
                    return Results.Json(new { error = "invalid_client_metadata", error_description = requestUriError }, statusCode: 400);
            }
        }
        var webUriError =
            DynamicClientMetadataValidator.ValidateOptionalWebUri("client_uri", request.ClientUri)
            ?? DynamicClientMetadataValidator.ValidateOptionalWebUri("logo_uri", request.LogoUri)
            ?? DynamicClientMetadataValidator.ValidateOptionalWebUri("policy_uri", request.PolicyUri)
            ?? DynamicClientMetadataValidator.ValidateOptionalWebUri("tos_uri", request.TosUri);
        if (webUriError != null)
            return Results.Json(new { error = "invalid_client_metadata", error_description = webUriError }, statusCode: 400);
        if (request.Jwks != null && !string.IsNullOrEmpty(request.JwksUri))
            return Results.Json(new { error = "invalid_client_metadata", error_description = "jwks and jwks_uri are mutually exclusive" }, statusCode: 400);
        var keysError = DynamicClientMetadataValidator.ValidatePrivateKeyJwtKeys(authMethod, request.Jwks, request.JwksUri);
        if (keysError != null)
            return Results.Json(new { error = "invalid_client_metadata", error_description = keysError }, statusCode: 400);
        var mtlsThumbprintsError = DynamicClientMetadataValidator.ResolveMtlsThumbprints(authMethod, request.Jwks, out var mtlsThumbprintsJson);
        if (mtlsThumbprintsError != null)
            return Results.Json(new { error = "invalid_client_metadata", error_description = mtlsThumbprintsError }, statusCode: 400);
        if (request.DefaultMaxAge.HasValue && request.DefaultMaxAge.Value < 0)
            return Results.Json(new { error = "invalid_client_metadata", error_description = "default_max_age must be a non-negative integer" }, statusCode: 400);
        if (!string.IsNullOrEmpty(request.IdTokenSignedResponseAlg) || !string.IsNullOrEmpty(request.UserinfoSignedResponseAlg))
        {
            var activeSigningAlg = await db.SigningKeys
                .AsNoTracking()
                .Where(k => k.TenantId == client.TenantId && k.Use == "sig" && k.RetiredAt == null)
                .OrderByDescending(k => k.CreatedAt)
                .ThenByDescending(k => k.Id)
                .Select(k => k.Alg)
                .FirstOrDefaultAsync(http.RequestAborted)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(activeSigningAlg))
            {
                logger.LogError("PUT /register/{ClientId} no active signing key for tenant {TenantId}", clientId, client.TenantId);
                return Results.Json(
                    new { error = "server_error", error_description = "Server configuration error" },
                    statusCode: 500);
            }

            if (!string.IsNullOrEmpty(request.IdTokenSignedResponseAlg))
            {
                if (string.Equals(request.IdTokenSignedResponseAlg, "none", StringComparison.OrdinalIgnoreCase))
                    return Results.Json(new { error = "invalid_client_metadata", error_description = "id_token_signed_response_alg 'none' is not supported" }, statusCode: 400);
                if (!string.Equals(request.IdTokenSignedResponseAlg, activeSigningAlg, StringComparison.Ordinal))
                    return Results.Json(new { error = "invalid_client_metadata", error_description = $"id_token_signed_response_alg must match tenant active signing algorithm: {activeSigningAlg}" }, statusCode: 400);
            }

            if (!string.IsNullOrEmpty(request.UserinfoSignedResponseAlg))
            {
                if (string.Equals(request.UserinfoSignedResponseAlg, "none", StringComparison.OrdinalIgnoreCase))
                    return Results.Json(new { error = "invalid_client_metadata", error_description = "userinfo_signed_response_alg 'none' is not supported" }, statusCode: 400);
                if (!string.Equals(request.UserinfoSignedResponseAlg, activeSigningAlg, StringComparison.Ordinal))
                    return Results.Json(new { error = "invalid_client_metadata", error_description = $"userinfo_signed_response_alg must match tenant active signing algorithm: {activeSigningAlg}" }, statusCode: 400);
            }
        }

        var encryptionError =
            DynamicClientMetadataValidator.ValidateEncryption("id_token", request.IdTokenEncryptedResponseAlg, request.IdTokenEncryptedResponseEnc)
            ?? DynamicClientMetadataValidator.ValidateEncryption("userinfo", request.UserinfoEncryptedResponseAlg, request.UserinfoEncryptedResponseEnc);
        if (encryptionError != null)
            return Results.Json(new { error = "invalid_client_metadata", error_description = encryptionError }, statusCode: 400);

        RegistrationHandler.ApplyClientMetadata(client, request, grantTypes, responseTypes, authMethod, appType);
        client.M2MMtlsThumbprintsJson = mtlsThumbprintsJson;

        // RFC 7592 §2.2: the PUT replaces the client metadata, so the scope set is replaced with it. A dynamically
        // registered client gets exactly the scopes it registers for (the same rule as at registration): the scopes
        // that exist for this tenant are assigned, the protected scopes (tenants, admin API) are never
        // self-assignable, and the scopes the client no longer registers for are dropped.
        var requestedScopes = string.IsNullOrWhiteSpace(request.Scope)
            ? ClientProvisioning.DefaultScopes
            : request.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var assignedScopes = await ClientProvisioning.ReplaceScopesAsync(
            db,
            client,
            requestedScopes.Where(s => !ClientProvisioning.IsProtectedScope(s)).ToList(),
            http.RequestAborted).ConfigureAwait(false);
        client.Scope = assignedScopes.Count > 0 ? string.Join(' ', assignedScopes) : null;

        // Rotate the registration access token (RFC 7592 §3): the presented token is invalidated
        // in the same save as the metadata update and the replacement is returned once.
        var previousTokens = await db.DynamicRegistrationTokens.Where(t => t.ClientId == clientId).ToListAsync();
        db.DynamicRegistrationTokens.RemoveRange(previousTokens);
        var registrationToken = RegistrationHandler.GenerateRegistrationAccessToken();
        db.DynamicRegistrationTokens.Add(new DynamicRegistrationToken
        {
            Id = Guid.NewGuid().ToString(),
            ClientId = clientId,
            TokenHash = HashRegistrationToken(registrationToken),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = _authOptions.RegistrationAccessTokenLifetimeSeconds > 0
                ? DateTime.UtcNow.AddSeconds(_authOptions.RegistrationAccessTokenLifetimeSeconds)
                : null
        });

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent request already rotated (or deleted) the registration access token.
            logger.LogWarning("PUT /register/{ClientId} registration access token was rotated concurrently", clientId);
            return Results.Json(
                new { error = "invalid_token", error_description = "Invalid registration access token" },
                statusCode: 401);
        }
        await clientStore.InvalidateClientCacheAsync(client.ClientId, client.TenantId, http.RequestAborted).ConfigureAwait(false);

        logger.LogInformation("Updated client configuration for {ClientId}", clientId);

        // Build response with updated client metadata
        var response = BuildClientResponse(client, http);
        response.RegistrationAccessToken = registrationToken;
        return Results.Json(response, RegistrationHandler.ClientResponseJsonOptions, statusCode: 200);
    }

    public async Task<IResult> DeleteClientAsync(HttpContext http, string clientId)
    {
        // Check feature flags
        var featureError = await CheckFeatureFlagsAsync("DELETE", http.RequestAborted).ConfigureAwait(false);
        if (featureError != null) return featureError;

        var (client, error) = await ValidateAccessAndGetClientAsync(http, clientId);
        if (error != null) return error;
        if (client == null) return Results.NotFound();

        // Revoke every live token issued to the client so a deleted registration cannot keep using them.
        var now = DateTimeOffset.UtcNow;
        var liveTokens = db.Tokens.Where(t => t.TenantId == client.TenantId && t.ClientId == client.ClientId && t.RevokedAt == null);

        // Delete associated registration tokens
        if (db.Database.IsInMemory())
        {
            foreach (var issued in await liveTokens.ToListAsync())
            {
                issued.RevokedAt = now;
            }
            var tokens = await db.DynamicRegistrationTokens.Where(t => t.ClientId == clientId).ToListAsync();
            db.DynamicRegistrationTokens.RemoveRange(tokens);
            var secrets = await db.ClientSecrets.Where(s => s.ClientId == client.Id).ToListAsync();
            db.ClientSecrets.RemoveRange(secrets);
            var scopes = await db.ClientScopes.Where(s => s.ClientId == client.Id).ToListAsync();
            db.ClientScopes.RemoveRange(scopes);
        }
        else
        {
            await liveTokens.ExecuteUpdateAsync(t => t.SetProperty(x => x.RevokedAt, now));

            // Replaced .ToListAsync() + .RemoveRange() with .ExecuteDeleteAsync() for performance
            await db.DynamicRegistrationTokens
                .Where(t => t.ClientId == clientId)
                .ExecuteDeleteAsync();

            // Delete associated client secrets
            await db.ClientSecrets
                .Where(s => s.ClientId == client.Id)
                .ExecuteDeleteAsync();

            // Delete associated client scopes
            await db.ClientScopes
                .Where(s => s.ClientId == client.Id)
                .ExecuteDeleteAsync();
        }

        // Delete the client
        db.Clients.Remove(client);

        await db.SaveChangesAsync();
        await clientStore.InvalidateClientCacheAsync(client.ClientId, client.TenantId, http.RequestAborted).ConfigureAwait(false);

        logger.LogInformation("Deleted dynamically registered client {ClientId}", clientId);

        return Results.NoContent();
    }

    private async Task<(Client? client, IResult? error)> ValidateAccessAndGetClientAsync(HttpContext http, string clientId)
    {
        var tenant = tenantAccessor.CurrentTenant;
        if (tenant == null || tenant.TenantId == Guid.Empty)
        {
            logger.LogWarning("/register/{ClientId} tenant resolution failed", clientId);
            return (null, Results.Json(
                new { error = "server_error", error_description = "Tenant resolution failed" },
                statusCode: 500));
        }

        // Extract registration_access_token from Authorization header
        var authHeader = http.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return (null, Results.Json(
                new { error = "invalid_token", error_description = "Missing or invalid Authorization header" },
                statusCode: 401));
        }

        var token = authHeader["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(token))
        {
            return (null, Results.Json(
                new { error = "invalid_token", error_description = "Empty bearer token" },
                statusCode: 401));
        }

        // Hash the token to compare with stored hash
        var tokenHash = HashRegistrationToken(token);

        // Verify the registration access token exists and matches the client
        var regToken = await db.DynamicRegistrationTokens
            .FirstOrDefaultAsync(t => t.ClientId == clientId && t.TokenHash == tokenHash);

        if (regToken == null)
        {
            logger.LogWarning("/register/{ClientId} invalid registration access token", clientId);
            return (null, Results.Json(
                new { error = "invalid_token", error_description = "Invalid registration access token" },
                statusCode: 401));
        }

        // Check token expiry if set
        if (regToken.ExpiresAt.HasValue && regToken.ExpiresAt.Value < DateTime.UtcNow)
        {
            logger.LogWarning("/register/{ClientId} registration access token expired", clientId);
            return (null, Results.Json(
                new { error = "invalid_token", error_description = "Registration access token has expired" },
                statusCode: 401));
        }

        // Get the client
        var client = await db.Clients
            .FirstOrDefaultAsync(c => c.ClientId == clientId && c.TenantId == tenant.TenantId);

        if (client == null)
        {
            logger.LogWarning("/register/{ClientId} client not found", clientId);
            return (null, Results.Json(
                new { error = "invalid_client", error_description = "Client not found" },
                statusCode: 404));
        }

        return (client, null);
    }

    private ClientRegistrationResponse BuildClientResponse(Client client, HttpContext http)
    {
        // Parse stored JSON arrays
        List<string> redirectUris = new();
        if (!string.IsNullOrEmpty(client.AllowedLoginRedirectUrisJson))
        {
            redirectUris = JsonSerializer.Deserialize<List<string>>(client.AllowedLoginRedirectUrisJson) ?? new List<string>();
        }

        var postLogoutUris = ParseStringList(client.AllowedLogoutRedirectUrisJson);

        return new ClientRegistrationResponse
        {
            ClientId = client.ClientId,
            ClientSecret = null, // Never return client_secret on GET/PUT
            ClientIdIssuedAt = 0, // We don't track this
            ClientSecretExpiresAt = 0, // 0 = never expires
            RegistrationClientUri = $"{http.GetIssuer().TrimEnd('/')}/register/{client.ClientId}"!,
            RedirectUris = redirectUris,
            TokenEndpointAuthMethod = client.TokenEndpointAuthMethod,
            GrantTypes = ParseStringList(client.GrantTypesJson),
            ResponseTypes = ParseStringList(client.ResponseTypesJson),
            ClientName = client.ClientName,
            ClientUri = client.ClientUri,
            LogoUri = client.LogoUri,
            Scope = client.Scope,
            Contacts = ParseStringList(client.ContactsJson),
            TosUri = client.TosUri,
            PolicyUri = client.PolicyUri,
            SubjectType = client.SubjectType,
            ApplicationType = client.ApplicationType,
            SectorIdentifierUri = client.SectorIdentifierUri,
            JwksUri = client.PublicJwksUri,
            Jwks = !string.IsNullOrEmpty(client.PublicJwksJson)
                ? JsonSerializer.Deserialize<object>(client.PublicJwksJson)
                : null,
            SoftwareId = client.SoftwareId,
            SoftwareVersion = client.SoftwareVersion,
            IdTokenSignedResponseAlg = client.IdTokenSignedResponseAlg,
            IdTokenEncryptedResponseAlg = client.IdTokenEncryptedResponseAlg,
            IdTokenEncryptedResponseEnc = client.IdTokenEncryptedResponseEnc,
            UserinfoSignedResponseAlg = client.UserInfoSignedResponseAlg,
            UserinfoEncryptedResponseAlg = client.UserInfoEncryptedResponseAlg,
            UserinfoEncryptedResponseEnc = client.UserInfoEncryptedResponseEnc,
            RequestObjectSigningAlg = client.RequestObjectSigningAlg,
            InitiateLoginUri = client.InitiateLoginUri,
            RequestUris = ParseStringList(client.RequestUrisJson),
            BackchannelLogoutUri = client.BackChannelLogoutUri,
            BackchannelLogoutSessionRequired = client.BackChannelLogoutSessionRequired,
            FrontchannelLogoutUri = client.FrontChannelLogoutUri,
            FrontchannelLogoutSessionRequired = client.FrontChannelLogoutSessionRequired,
            PostLogoutRedirectUris = postLogoutUris,
            DefaultMaxAge = client.DefaultMaxAge,
            RequireAuthTime = client.RequireAuthTime,
            DefaultAcrValues = !string.IsNullOrWhiteSpace(client.DefaultAcrValuesJson)
                ? System.Text.Json.JsonSerializer.Deserialize<List<string>>(client.DefaultAcrValuesJson)
                : null
        };
    }

    internal static List<string>? ParseStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize<List<string>>(json);
    }

    private static string HashRegistrationToken(string token)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToBase64String(bytes);
    }

    private async Task<IResult?> CheckFeatureFlagsAsync(string method, CancellationToken ct)
    {
        if (!_authOptions.EnableDynamicClientRegistration)
        {
            logger.LogWarning("{Method} /register/{{clientId}} called but dynamic client registration is disabled", method);
            return Results.Json(
                new { error = "invalid_request", error_description = "Dynamic client registration is not enabled" },
                statusCode: 400);
        }

        var platformSettings = await platformSettingsService.GetSettingsAsync().ConfigureAwait(false);
        if (!platformSettings.DynamicClientRegistrationEnabled)
        {
            logger.LogWarning("{Method} /register/{{clientId}} called but dynamic client registration is disabled by platform settings", method);
            return Results.Json(
                new { error = "invalid_request", error_description = "Dynamic client registration is not enabled" },
                statusCode: 400);
        }

        var dcrRealmId = await GetDynamicClientRegistrationRealmIdAsync(tenantAccessor.CurrentTenant?.TenantId, ct).ConfigureAwait(false);
        if (dcrRealmId == null)
        {
            logger.LogWarning("{Method} /register/{{clientId}} called but tenant has no dynamic registration realm configured", method);
            return Results.Json(
                new { error = "invalid_request", error_description = "Dynamic client registration is not enabled for this tenant" },
                statusCode: 400);
        }

        if (!_authOptions.EnableClientConfigurationEndpoint)
        {
            logger.LogWarning("{Method} /register/{{clientId}} called but client configuration endpoint is disabled", method);
            return Results.Json(
                new { error = "invalid_request", error_description = "Client configuration management is not enabled" },
                statusCode: 400);
        }

        return null;
    }

    private async Task<Guid?> GetDynamicClientRegistrationRealmIdAsync(Guid? tenantId, CancellationToken ct)
    {
        if (tenantId is null || tenantId.Value == Guid.Empty)
        {
            return null;
        }

        var settingsJson = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId.Value)
            .Select(t => t.SettingsJson)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return null;
        }

        try
        {
            var settings = JsonSerializer.Deserialize<TenantSettings>(settingsJson);
            return settings?.Auth?.DynamicClientRegistrationRealmId;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
