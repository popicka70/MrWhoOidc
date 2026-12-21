using Microsoft.EntityFrameworkCore;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Persistence.Extensions;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Utils;
using MrWhoOidc.Auth.Services.Authorization;

namespace MrWhoOidc.Auth.Services;

public record AuthorizeRequestResolution(
    AuthorizeRequest? Request,
    string? ClientId,
    string? ClientBucket,
    string Mode, // "query", "par", "jar"
    bool IsValid,
    string? Error,
    string? ErrorDescription,
    int RequestSize,
    string? ParId = null
);

/// <summary>
/// Service for resolving authorization requests from various sources (query, PAR, JAR).
/// </summary>
public interface IAuthorizeRequestResolver
{
    /// <summary>
    /// Resolves an authorization request.
    /// </summary>
    /// <param name="queryParams">The query parameters from the request.</param>
    /// <param name="requestUriRaw">The request_uri parameter if present.</param>
    /// <param name="roJwtFromQuery">The request parameter (JWT) if present.</param>
    /// <param name="issuer">The issuer URI.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The resolution result.</returns>
    Task<AuthorizeRequestResolution> ResolveAsync(
        IEnumerable<KeyValuePair<string, string>> queryParams,
        string? requestUriRaw,
        string? roJwtFromQuery,
        string issuer,
        CancellationToken ct = default);

    /// <summary>
    /// Resolves an authorization request with explicit options. Implementations that do not support an
    /// option fall back to the strict default behaviour.
    /// </summary>
    Task<AuthorizeRequestResolution> ResolveAsync(
        IEnumerable<KeyValuePair<string, string>> queryParams,
        string? requestUriRaw,
        string? roJwtFromQuery,
        string issuer,
        AuthorizeRequestResolveOptions options,
        CancellationToken ct = default)
        => ResolveAsync(queryParams, requestUriRaw, roJwtFromQuery, issuer, ct);
}

/// <summary>Options for resolving an authorization request.</summary>
/// <param name="ResumingInteraction">
/// The request resumes a login/consent interaction that this browser started for the same request object,
/// so the request object's jti was already recorded in the replay cache by the first pass.
/// </param>
public sealed record AuthorizeRequestResolveOptions(bool ResumingInteraction = false)
{
    public static AuthorizeRequestResolveOptions Default { get; } = new();
}

public sealed class AuthorizeRequestResolver(
    IRequestObjectValidator requestObjects,
    IPushedAuthorizationRequestStore parStore,
    AuthDbContext db,
    IOptions<AuthOptions> authOptions,
    ILogger<AuthorizeRequestResolver> logger,
    RequestObjectUriFetcher? requestObjectUriFetcher = null) : IAuthorizeRequestResolver
{
    public Task<AuthorizeRequestResolution> ResolveAsync(
        IEnumerable<KeyValuePair<string, string>> queryParams,
        string? requestUriRaw,
        string? roJwtFromQuery,
        string issuer,
        CancellationToken ct = default)
        => ResolveAsync(queryParams, requestUriRaw, roJwtFromQuery, issuer, AuthorizeRequestResolveOptions.Default, ct);

    public async Task<AuthorizeRequestResolution> ResolveAsync(
        IEnumerable<KeyValuePair<string, string>> queryParams,
        string? requestUriRaw,
        string? roJwtFromQuery,
        string issuer,
        AuthorizeRequestResolveOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var query = queryParams.ToDictionary(x => x.Key, x => x.Value);

        // Compute initial client bucket from query
        string? rawClientId = query.TryGetValue(OAuthConstants.Parameters.ClientId, out var cid) ? cid : null;
        string clientBucket = string.IsNullOrEmpty(rawClientId) ? "unknown" : Bucketization.BucketizeClientId(rawClientId);
        string mode = "query";

        // Calculate request size (approx)
        int requestSize = 0;
        foreach (var kvp in query)
        {
            requestSize += Encoding.UTF8.GetByteCount(kvp.Key) + Encoding.UTF8.GetByteCount(kvp.Value) + 1; // +1 for = or &
        }

        // JAR size check
        var maxBytes = authOptions.Value.RequestObjectMaxBytes;
        if (!string.IsNullOrEmpty(roJwtFromQuery))
        {
            if (maxBytes > 0 && Encoding.UTF8.GetByteCount(roJwtFromQuery) > maxBytes)
            {
                logger.LogWarning("JAR size too large client={Client}", clientBucket);
                return new AuthorizeRequestResolution(null, rawClientId, clientBucket, mode, false, "invalid_request", "request object too large", requestSize);
            }
        }

        // PAR resolution
        bool hasRequestUri = !string.IsNullOrWhiteSpace(requestUriRaw);
        bool isPar = TryExtractParId(requestUriRaw, out var parId);
        string? requestJwt = roJwtFromQuery;
        var usedExternalRequestUri = false;
        if (hasRequestUri && !isPar)
        {
            // External request_uri (OIDC Core 6.2 / RFC 9101 §5.5): the request object is fetched from the
            // client's pre-registered request_uri and then validated like a request parameter.
            // request and request_uri are mutually exclusive (OIDC Core 15.1 / RFC 9101).
            if (!string.IsNullOrEmpty(roJwtFromQuery))
            {
                logger.LogWarning("request and request_uri are mutually exclusive client={Client}", clientBucket);
                return new AuthorizeRequestResolution(null, rawClientId, clientBucket, "request_uri", false, "invalid_request", "request and request_uri are mutually exclusive", requestSize);
            }

            if (requestObjectUriFetcher is null)
            {
                logger.LogWarning("request_uri resolver unavailable client={Client}", clientBucket);
                return new AuthorizeRequestResolution(null, rawClientId, clientBucket, "request_uri", false, "request_uri_not_supported", "request_uri by reference is not supported", requestSize);
            }

            var external = await requestObjectUriFetcher.TryFetchAsync(
                requestUriRaw!, // non-empty: guarded by hasRequestUri above
                rawClientId,
                ct).ConfigureAwait(false);
            if (!external.Success || string.IsNullOrEmpty(external.RequestJwt))
            {
                logger.LogWarning("External request_uri resolution failed client={Client} error={Error}", clientBucket, external.Error ?? "invalid_request");
                return new AuthorizeRequestResolution(null, rawClientId, clientBucket, "request_uri", false, external.Error ?? "invalid_request", external.ErrorDescription ?? "Invalid request_uri", requestSize);
            }

            requestJwt = external.RequestJwt;
            usedExternalRequestUri = true;
        }
        if (isPar)
        {
            mode = "par";
        }

        // JAR validation
        AuthorizeRequest? jarRequest = null;
        string? jarClientId = null;
        if (!string.IsNullOrEmpty(requestJwt))
        {
            mode = isPar ? "par" : (usedExternalRequestUri ? "request_uri" : "jar");
            var aud = issuer.TrimEnd('/') + "/authorize";
            // When resuming an interaction started for this very request object, its jti is already in the
            // replay cache (recorded by the first pass); signature, lifetime and audience are still re-validated.
            var validation = await requestObjects.ValidateAsync(
                requestJwt,
                aud,
                new RequestObjectValidationOptions(SkipReplayCheck: options.ResumingInteraction),
                ct);
            if (!validation.IsValid)
            {
                logger.LogWarning("Invalid request object client={Client} reason={Reason}", clientBucket, validation.Error ?? "invalid_request_object");
                return new AuthorizeRequestResolution(null, rawClientId, clientBucket, mode, false, validation.Error ?? "invalid_request", validation.ErrorDescription ?? "Invalid request object", requestSize);
            }
            jarRequest = validation.Request;
            jarClientId = validation.ClientId;

            if (!string.IsNullOrEmpty(jarClientId)) clientBucket = Bucketization.BucketizeClientId(jarClientId);

            // Require PAR check
            var requirePar = authOptions.Value.RequirePar || (jarClientId is not null && authOptions.Value.RequireParClients.Contains(jarClientId, StringComparer.Ordinal));
            if (requirePar && !isPar)
            {
                logger.LogWarning("PAR required client={Client}", clientBucket);
                return new AuthorizeRequestResolution(null, jarClientId, clientBucket, mode, false, "invalid_request", "PAR required for this client", requestSize);
            }
        }

        AuthorizeRequest effectiveReq;
        if (isPar)
        {
            var entry = parStore.TryGetById(parId!);
            if (entry is null)
            {
                logger.LogWarning("Invalid or expired request_uri client={Client}", clientBucket);
                return new AuthorizeRequestResolution(null, rawClientId, clientBucket, mode, false, "invalid_request", "Invalid or expired request_uri", requestSize);
            }
            // RFC 9126 §4: the request_uri is bound to the client that pushed it, and client_id is required.
            if (string.IsNullOrEmpty(rawClientId) || !string.Equals(rawClientId, entry.ClientId, StringComparison.Ordinal))
            {
                logger.LogWarning("PAR client_id mismatch client={Client}", clientBucket);
                return new AuthorizeRequestResolution(null, rawClientId, clientBucket, mode, false, "invalid_request", "client_id does not match the pushed authorization request", requestSize);
            }

            clientBucket = Bucketization.BucketizeClientId(entry.ClientId);
            // Only the pushed parameters are authoritative; front-channel values (incl. state) are ignored.
            effectiveReq = entry.Request;
        }
        else if (jarRequest is not null)
        {
            // Merge query params into jarRequest
            var qp = MapQueryToRequest(query);

            // client_id must match
            if (!string.IsNullOrEmpty(qp.client_id) && !string.Equals(qp.client_id, jarClientId, StringComparison.Ordinal))
            {
                logger.LogWarning("client_id mismatch client={Client}", clientBucket);
                return new AuthorizeRequestResolution(null, jarClientId, clientBucket, mode, false, "invalid_request", "client_id in query does not match request object", requestSize);
            }

            // Immutability check (RFC 9101 §6.3): signed request object values are authoritative, including state.
            if (!IsSameOrEmpty(qp.response_type, jarRequest.response_type) ||
                !IsSameOrEmpty(qp.redirect_uri, jarRequest.redirect_uri) ||
                !IsSameOrEmpty(qp.scope, jarRequest.scope) ||
                !IsSameOrEmpty(qp.state, jarRequest.state) ||
                !IsSameOrEmpty(qp.nonce, jarRequest.nonce) ||
                !IsSameOrEmpty(qp.code_challenge, jarRequest.code_challenge) ||
                !IsSameOrEmpty(qp.code_challenge_method, jarRequest.code_challenge_method) ||
                !IsSameOrEmpty(qp.resource, jarRequest.resource) ||
                !IsSameOrEmpty(qp.response_mode, jarRequest.response_mode))
            {
                logger.LogWarning("Immutable conflict client={Client}", clientBucket);
                return new AuthorizeRequestResolution(null, jarClientId, clientBucket, mode, false, "invalid_request", "Query parameter conflicts with immutable request object", requestSize);
            }

            effectiveReq = jarRequest;
        }
        else
        {
            effectiveReq = MapQueryToRequest(query);
        }

        // Default client ID resolution
        if (string.IsNullOrWhiteSpace(effectiveReq.client_id))
        {
            var defaultClientId = await db.ResolveDefaultClientIdAsync(ct);
            if (!string.IsNullOrWhiteSpace(defaultClientId))
            {
                effectiveReq = effectiveReq with { client_id = defaultClientId };
                clientBucket = Bucketization.BucketizeClientId(defaultClientId);
            }
        }

        if (!isPar && await IsParRequiredAsync(effectiveReq.client_id, ct).ConfigureAwait(false))
        {
            logger.LogWarning("PAR required client={Client}", clientBucket);
            return new AuthorizeRequestResolution(null, effectiveReq.client_id, clientBucket, mode, false, "invalid_request", "PAR required for this client", requestSize);
        }

        return new AuthorizeRequestResolution(effectiveReq, effectiveReq.client_id, clientBucket, mode, true, null, null, requestSize, parId);
    }

    /// <summary>
    /// PAR is required globally (<see cref="AuthOptions.RequirePar"/>), for configured client ids, or per client
    /// (<see cref="Client.RequirePar"/>). Applies to every non-PAR request, not only request objects.
    /// </summary>
    private async Task<bool> IsParRequiredAsync(string? clientId, CancellationToken ct)
    {
        var options = authOptions.Value;
        if (options.RequirePar) return true;
        if (string.IsNullOrEmpty(clientId)) return false;
        if (options.RequireParClients.Contains(clientId, StringComparer.Ordinal)) return true;

        return await db.Clients
            .AsNoTracking()
            .AnyAsync(c => c.ClientId == clientId && c.RequirePar, ct)
            .ConfigureAwait(false);
    }

    private static AuthorizeRequest MapQueryToRequest(Dictionary<string, string> query)
    {
        return new AuthorizeRequest(
            response_type: Get(query, OAuthConstants.Parameters.ResponseType),
            client_id: Get(query, OAuthConstants.Parameters.ClientId),
            redirect_uri: Get(query, OAuthConstants.Parameters.RedirectUri),
            scope: Get(query, OAuthConstants.Parameters.Scope),
            state: Get(query, OAuthConstants.Parameters.State),
            nonce: Get(query, OAuthConstants.Parameters.Nonce),
            code_challenge: Get(query, OAuthConstants.Parameters.CodeChallenge),
            code_challenge_method: Get(query, OAuthConstants.Parameters.CodeChallengeMethod),
            resource: Get(query, OAuthConstants.Parameters.Resource),
            response_mode: Get(query, OAuthConstants.Parameters.ResponseMode),
            prompt: Get(query, OAuthConstants.Parameters.Prompt),
            max_age: Get(query, OAuthConstants.Parameters.MaxAge),
            id_token_hint: Get(query, OAuthConstants.Parameters.IdTokenHint),
            login_hint: Get(query, OAuthConstants.Parameters.LoginHint),
            acr_values: Get(query, OAuthConstants.Parameters.AcrValues),
            display: Get(query, OAuthConstants.Parameters.Display),
            ui_locales: Get(query, OAuthConstants.Parameters.UiLocales),
            claims: Get(query, OAuthConstants.Parameters.Claims),
            authorization_details: Get(query, OAuthConstants.Parameters.AuthorizationDetails)
        );
    }

    private static string? Get(Dictionary<string, string> d, string key) => d.TryGetValue(key, out var v) ? v : null;

    private static bool TryExtractParId(string? requestUri, out string? parId)
    {
        parId = null;
        if (string.IsNullOrEmpty(requestUri)) return false;

        // URN form urn:ietf:params:oauth:request_uri:{id}
        const string urnPrefix = "urn:ietf:params:oauth:request_uri:";
        if (requestUri.StartsWith(urnPrefix, StringComparison.Ordinal))
        {
            parId = requestUri.Substring(urnPrefix.Length);
            return !string.IsNullOrWhiteSpace(parId);
        }

        // Absolute URL like https://issuer/par/{id}
        if (Uri.TryCreate(requestUri, UriKind.Absolute, out var uri))
        {
            var segments = uri.AbsolutePath.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            // Expect .../par/{id}
            if (segments.Length >= 2 && string.Equals(segments[^2], "par", StringComparison.OrdinalIgnoreCase))
            {
                parId = segments[^1];
                return !string.IsNullOrWhiteSpace(parId);
            }

            return false;
        }

        // Fallback: treat bare IDs as PAR handles.
        parId = requestUri;
        return true;
    }

    private static bool IsSameOrEmpty(string? queryVal, string? jarVal)
    {
        if (string.IsNullOrEmpty(queryVal)) return true;
        return string.Equals(queryVal, jarVal, StringComparison.Ordinal);
    }
}
