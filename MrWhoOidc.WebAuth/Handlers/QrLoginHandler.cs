using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.Authorization;
using MrWhoOidc.Auth.Options;
using MrWhoOidc.WebAuth.Observability;
using MrWhoOidc.WebAuth.Services;
using MrWhoOidc.Auth.Utils;
using MrWhoOidc.Auth.Security;
using MrWhoOidc.WebAuth.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;

namespace MrWhoOidc.WebAuth.Handlers;

public interface IQrLoginHandler
{
    Task<IResult> InitiateAsync(HttpContext http);
    Task<IResult> InitiateAsync(HttpContext http, AuthorizeValidationResult validationResult, AuthorizeRequest request);
    Task<IResult> GetStatusAsync(HttpContext http, string sessionToken);
    Task<IResult> ConfirmAsync(HttpContext http);
    Task<IResult> CancelAsync(HttpContext http);
    Task<IResult> MobileLandingAsync(HttpContext http);
    Task<IResult> ConfirmPageAsync(HttpContext http);
    Task<IResult> CompleteAsync(HttpContext http, string sessionToken);
}

public sealed class QrLoginHandler : IQrLoginHandler
{
    private readonly IQrLoginService _qrService;
    private readonly IQrCodeGenerator _qrCodeGenerator;
    private readonly IAuthorizationCodeService _authCodeService;
    private readonly AuthDbContext _db;
    private readonly ILogger<QrLoginHandler> _logger;
    private readonly IAuditSink _audit;
    private readonly IOptions<QrLoginOptions> _options;
    private readonly ILoginContinuationStore _continuationStore;
    private readonly IUserClientAssignmentService _userAssignments;
    private readonly IConsentProcessor _consentProcessor;
    private readonly IAuthorizationMetadataService? _metadataService;

    public QrLoginHandler(
        IQrLoginService qrService,
        IQrCodeGenerator qrCodeGenerator,
        IAuthorizationCodeService authCodeService,
        AuthDbContext db,
        ILogger<QrLoginHandler> logger,
        IAuditSink audit,
        IOptions<QrLoginOptions> options,
        ILoginContinuationStore continuationStore,
        IUserClientAssignmentService userAssignments,
        IConsentProcessor consentProcessor,
        IAuthorizationMetadataService? metadataService = null)
    {
        _qrService = qrService;
        _qrCodeGenerator = qrCodeGenerator;
        _authCodeService = authCodeService;
        _db = db;
        _logger = logger;
        _audit = audit;
        _options = options;
        _continuationStore = continuationStore;
        _userAssignments = userAssignments;
        _consentProcessor = consentProcessor;
        _metadataService = metadataService;
    }

    public async Task<IResult> InitiateAsync(HttpContext http)
    {
        // This method is for direct QR initiation without validation
        // Extract parameters from query string for backward compatibility
        _logger.LogWarning("⚠️ PARAMETERLESS InitiateAsync(HttpContext) called - this should NOT be called from AuthorizeHandler!");
        var opts = _options.Value;
        _logger.LogInformation("QR login initiate called from {IP}, Path: {Path}",
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            http.Request.Path);

        if (!opts.Enabled)
        {
            _logger.LogWarning("QR login attempt rejected: feature is disabled");
            return Results.BadRequest("QR login is not enabled");
        }

        // Extract parameters
        var clientIdStr = http.Request.Query["client_id"].ToString();
        var returnUrlStr = http.Request.Query["returnUrl"].ToString();
        var stateStr = http.Request.Query["state"].ToString();
        var nonceStr = http.Request.Query["nonce"].ToString();
        var scopeStr = http.Request.Query["scope"].ToString();
        var codeChallengeStr = http.Request.Query["code_challenge"].ToString();
        var codeChallengeMethodStr = http.Request.Query["code_challenge_method"].ToString();

        _logger.LogDebug("QR login parameters present: hasClientId={HasClientId}, hasReturnUrl={HasReturnUrl}, hasState={HasState}, hasNonce={HasNonce}, scopeLen={ScopeLen}, hasCodeChallenge={HasCodeChallenge}, codeChallengeMethod={CodeChallengeMethod}",
            !string.IsNullOrEmpty(clientIdStr),
            !string.IsNullOrEmpty(returnUrlStr),
            !string.IsNullOrEmpty(stateStr),
            !string.IsNullOrEmpty(nonceStr),
            scopeStr?.Length ?? 0,
            !string.IsNullOrEmpty(codeChallengeStr),
            codeChallengeMethodStr ?? "(null)");

        if (string.IsNullOrEmpty(clientIdStr) || string.IsNullOrEmpty(returnUrlStr))
        {
            _logger.LogWarning("QR login rejected: missing required parameters. clientId={HasClientId}, returnUrl={HasReturnUrl}",
                !string.IsNullOrEmpty(clientIdStr),
                !string.IsNullOrEmpty(returnUrlStr));
            return Results.BadRequest("Missing required parameters");
        }

        // Default values
        if (string.IsNullOrEmpty(codeChallengeMethodStr))
        {
            _logger.LogDebug("Using default code challenge method: S256");
            codeChallengeMethodStr = OAuthConstants.CodeChallengeMethods.S256;
        }

        if (string.IsNullOrEmpty(scopeStr))
        {
            _logger.LogDebug("Using default scope: {Scope}", OidcConstants.Scopes.OpenId);
            scopeStr = OidcConstants.Scopes.OpenId;
        }

        // Generate PKCE if not present
        if (string.IsNullOrEmpty(codeChallengeStr))
        {
            _logger.LogDebug("Generating PKCE challenge (not provided by client)");
            var (verifier, challenge) = GeneratePkce();
            codeChallengeStr = challenge;
            // Store verifier in session for desktop to use later
            http.Session.SetString("pkce_verifier", verifier);
        }

        return await InitiateCoreAsync(http, clientIdStr, returnUrlStr, stateStr ?? string.Empty, nonceStr, scopeStr, codeChallengeStr, codeChallengeMethodStr);
    }

    public async Task<IResult> InitiateAsync(HttpContext http, AuthorizeValidationResult validationResult, AuthorizeRequest request)
    {
        // This method is for QR initiation from authorize flow (with validated request)
        _logger.LogInformation("✅ 3-PARAMETER InitiateAsync(HttpContext, AuthorizeValidationResult, AuthorizeRequest) called - CORRECT!");
        var opts = _options.Value;
        _logger.LogInformation("QR login initiate from authorize flow from {IP}, client={ClientId}",
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            validationResult.ClientId);

        if (!opts.Enabled)
        {
            _logger.LogWarning("QR login attempt rejected: feature is disabled");
            return Results.BadRequest("QR login is not enabled");
        }

        _logger.LogDebug("QR login from validated request: clientId={ClientId}, hasRedirectUri={HasRedirectUri}, scopeCount={ScopeCount}, hasNonce={HasNonce}",
            validationResult.ClientId,
            !string.IsNullOrEmpty(validationResult.RedirectUri),
            validationResult.Scopes?.Length ?? 0,
            !string.IsNullOrEmpty(validationResult.Nonce));

        var scope = string.Join(" ", validationResult.Scopes ?? new[] { OidcConstants.Scopes.OpenId });
        var state = request.state ?? string.Empty;

        return await InitiateCoreAsync(
            http,
            validationResult.ClientId!,
            validationResult.RedirectUri!,
            state,
            validationResult.Nonce,
            scope,
            validationResult.CodeChallenge!,
            validationResult.CodeChallengeMethod ?? "S256");
    }

    private async Task<IResult> InitiateCoreAsync(
        HttpContext http,
        string clientId,
        string returnUrl,
        string state,
        string? nonce,
        string scope,
        string codeChallenge,
        string codeChallengeMethod)
    {
        var opts = _options.Value;

        _logger.LogDebug("QR session creation: clientId={ClientId}, scope={Scope}, challenge={HasChallenge}",
            clientId,
            scope,
            !string.IsNullOrEmpty(codeChallenge));

        try
        {
            _logger.LogDebug("Creating QR session for client {ClientId} with scope {Scope}", clientId, scope);

            var created = await _qrService.CreateSessionAsync(
                clientId, returnUrl, codeChallenge, codeChallengeMethod,
                state ?? string.Empty, nonce, scope, QrInitiatorBinding.DescribeInitiator(http));
            var sessionToken = created.SessionToken;

            // H9: only this browser may later read the result (status/code) or complete the sign-in.
            QrInitiatorBinding.Issue(http, sessionToken, created.InitiatorSecret, created.ExpiresAt);

            _logger.LogInformation("QR login session created: {SessionTokenHash} for client {ClientId}",
                CryptoHelper.ComputeSha256Hex(sessionToken), clientId);

            _audit.Emit("qr.session.created", new
            {
                client_id = clientId,
                session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
                ip = http.Connection.RemoteIpAddress?.ToString(),
                expiry = opts.SessionLifetimeSeconds
            });

            // The Razor page regenerates the QR image from the session; it never takes the image from the query (H9).
            var qrPageUrl = $"/auth/qr?token={Uri.EscapeDataString(sessionToken)}";

            _logger.LogDebug("Redirecting to /auth/qr Razor page");
            return Results.Redirect(qrPageUrl);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating QR login session for client {ClientId}: {Message}",
                clientId, ex.Message);
            return Results.Problem("Failed to create QR login session");
        }
    }

    public async Task<IResult> GetStatusAsync(HttpContext http, string sessionToken)
    {
        _logger.LogDebug("QR status check for session {SessionTokenHash}", CryptoHelper.ComputeSha256Hex(sessionToken));

        var session = await _qrService.GetSessionAsync(sessionToken);

        if (session is null)
        {
            _logger.LogWarning("QR status check: session not found for token hash {Hash}", CryptoHelper.ComputeSha256Hex(sessionToken));
            return Results.Json(new { status = "not_found" }, statusCode: 404);
        }

        // H9: the status response carries the authorization code (OAuth) or the completion link (platform), so only
        // the browser that started the login may poll it. Holding the session token (it is in the QR code) is not enough.
        if (!QrInitiatorBinding.IsBound(http, session))
        {
            _logger.LogWarning("QR status check refused: request is not from the initiating browser, session {Hash}", CryptoHelper.ComputeSha256Hex(sessionToken));
            _audit.Emit("qr.status.refused", new
            {
                client_id = session.ClientId,
                session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
                ip = http.Connection.RemoteIpAddress?.ToString(),
                reason = "initiator_mismatch"
            });
            return Results.Json(new { status = "forbidden", message = "This login was started in a different browser." }, statusCode: 403);
        }

        if (session.ExpiresAt < DateTimeOffset.UtcNow)
        {
            _logger.LogDebug("QR session expired: {SessionTokenHash}", CryptoHelper.ComputeSha256Hex(sessionToken));
            await _qrService.ExpireSessionAsync(sessionToken);
            return Results.Json(new { status = "expired" });
        }

        _logger.LogDebug("QR session status: {Status} for client {ClientId}", session.Status, session.ClientId);

        // Determine redirect URL based on login type
        string? redirectUrl = null;
        if (session.Status == QrSessionStatus.Authenticated)
        {
            var isPlatformQrLogin = !session.ReturnUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            if (isPlatformQrLogin)
            {
                // Platform QR login - redirect to return URL with user ID for session creation
                redirectUrl = $"/auth/qr-complete?session={Uri.EscapeDataString(sessionToken)}";
            }
            else if (!string.IsNullOrEmpty(_qrService.GetAuthorizationCode(session)))
            {
                // OAuth QR login - redirect to callback with auth code
                redirectUrl = BuildCallbackUrl(session);
            }
        }

        var response = new
        {
            status = session.Status.ToString().ToLowerInvariant(),
            redirectUrl,
            completionRequired = session.Status == QrSessionStatus.Authenticated &&
                !session.ReturnUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase),
            message = session.Status switch
            {
                QrSessionStatus.Pending => "Waiting for mobile device to scan",
                QrSessionStatus.Scanned => "QR code scanned. Complete authentication on your mobile device.",
                QrSessionStatus.Authenticated => "Authentication successful! Redirecting...",
                QrSessionStatus.Expired => "QR code expired. Please refresh the page.",
                QrSessionStatus.Cancelled => "Login cancelled.",
                _ => null
            }
        };

        return Results.Json(response);
    }

    public async Task<IResult> ConfirmAsync(HttpContext http)
    {
        if (!await ValidatePostAsync(http))
        {
            return Results.BadRequest(new { success = false, message = "Invalid request verification token." });
        }

        _logger.LogInformation("QR confirm called from {IP}", http.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        var form = await http.Request.ReadFormAsync();
        var sessionToken = form["sessionToken"].ToString();

        if (string.IsNullOrEmpty(sessionToken))
        {
            _logger.LogWarning("QR confirm rejected: missing session token");
            return Results.BadRequest(new { success = false, message = "Missing session token" });
        }

        _logger.LogDebug("QR confirm for session hash {Hash}", CryptoHelper.ComputeSha256Hex(sessionToken));
        var session = await _qrService.GetSessionAsync(sessionToken);

        if (session is null)
        {
            _logger.LogWarning("QR confirm rejected: session not found for hash {Hash}", CryptoHelper.ComputeSha256Hex(sessionToken));
            return Results.NotFound(new { success = false, message = "Session not found" });
        }

        if (session.ExpiresAt < DateTimeOffset.UtcNow)
        {
            _logger.LogWarning("QR confirm rejected: session expired for client {ClientId}", session.ClientId);
            return Results.BadRequest(new { success = false, message = "QR code has expired" });
        }

        if (session.Status != QrSessionStatus.Scanned && session.Status != QrSessionStatus.Pending)
        {
            _logger.LogWarning("QR confirm rejected: invalid status {Status} for client {ClientId}", session.Status, session.ClientId);
            return Results.BadRequest(new { success = false, message = "Invalid session status" });
        }

        // Get authenticated user from mobile session
        var user = http.User;
        _logger.LogInformation("QR confirm: checking authentication, IsAuthenticated={IsAuth}, AuthType={AuthType}, Name={Name}",
            user.Identity?.IsAuthenticated,
            user.Identity?.AuthenticationType,
            user.Identity?.Name);

        if (!user.Identity?.IsAuthenticated ?? true)
        {
            _logger.LogWarning("QR confirm rejected: user not authenticated");
            return Results.Json(new { success = false, message = "You must be logged in to confirm this login request" }, statusCode: 401);
        }

        var userIdClaim = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        _logger.LogInformation("QR confirm: NameIdentifier claim={Claim}", userIdClaim ?? "(null)");

        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
        {
            _logger.LogWarning("QR confirm rejected: invalid user ID claim, got {Claim}", userIdClaim);
            return Results.Json(new { success = false, message = "Invalid user session" }, statusCode: 401);
        }

        // H9 number matching: the phone user must type the number shown on the screen that started the login. A
        // QR code or link that was sent to them (login-jacking) comes without that screen. One wrong guess cancels
        // the session, so the number cannot be brute-forced; a session without a number is refused.
        var matchCode = form["matchCode"].ToString().Trim();
        if (string.IsNullOrEmpty(matchCode) && !string.IsNullOrEmpty(session.MatchCode))
        {
            return Results.BadRequest(new { success = false, message = "Enter the number shown on the screen where you started the login." });
        }

        if (!QrInitiatorBinding.MatchCodeMatches(session.MatchCode, matchCode))
        {
            _logger.LogWarning("QR confirm rejected: match code mismatch for client {ClientId}; cancelling session", session.ClientId);
            await _qrService.UpdateStatusAsync(sessionToken, QrSessionStatus.Cancelled);
            _audit.Emit("qr.confirm", new
            {
                user_id = userId,
                client_id = session.ClientId,
                session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
                success = false,
                reason = "match_code_mismatch"
            });
            return Results.BadRequest(new
            {
                success = false,
                message = "The number does not match the one shown where the login was started. This login request has been cancelled."
            });
        }

        // The mobile session may outlive a deactivation; neither the platform nor the OAuth branch may sign the
        // user in on the desktop then.
        if (!await ActiveUserGate.IsActiveAsync(_db, userId, http.RequestAborted))
        {
            _logger.LogWarning("QR confirm rejected: user {UserId} is missing or deactivated", userId);
            _audit.Emit("qr.confirm", new { user_id = userId, client_id = session.ClientId, success = false, reason = "user_inactive" });
            return Results.Json(new { success = false, message = "This account is not active." }, statusCode: 403);
        }

        try
        {
            // Check if this is a platform QR login (relative URL) or OAuth QR login (absolute URL)
            var isPlatformQrLogin = !session.ReturnUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            _logger.LogInformation("QR confirm: isPlatformQrLogin={IsPlatform}, ReturnUrl={ReturnUrl}", isPlatformQrLogin, session.ReturnUrl);

            if (isPlatformQrLogin)
            {
                // Platform QR login - just mark as authenticated, no auth code needed
                // The desktop browser will sign in the user directly via cookie
                _logger.LogInformation("QR confirm: platform QR login for user {UserId}", userId);

                if (!await _qrService.UpdateStatusAsync(sessionToken, QrSessionStatus.Authenticated, userId, authCode: null))
                {
                    _logger.LogWarning("QR confirm rejected: session state changed concurrently for client {ClientId}", session.ClientId);
                    return Results.Json(new { success = false, message = "This QR login request is no longer active." }, statusCode: 409);
                }

                _logger.LogInformation("QR platform login confirmed: user {UserId}", userId);

                _audit.Emit("qr.confirm", new
                {
                    user_id = userId,
                    client_id = session.ClientId,
                    session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
                    platform_login = true,
                    success = true
                });

                return Results.Json(new
                {
                    success = true,
                    message = "Authentication confirmed. You may close this page."
                });
            }

            // OAuth QR login - generate authorization code
            _logger.LogInformation("QR confirm: generating auth code for client {ClientId}, user {UserId}", session.ClientId, userId);

            // V5: the QR branch of /authorize returns before the user<->client assignment and consent checks, so
            // they run here, against the user who confirms. The confirm page shows no scopes, so it cannot stand in
            // for consent: a client that needs consent must have it already.
            var (assigned, assignmentError) = await _userAssignments.EnsureAssignedAsync(userId, session.ClientId, user.FindFirst("idp")?.Value, http.RequestAborted);
            if (!assigned)
            {
                _audit.Emit("qr.confirm", new { user_id = userId, client_id = session.ClientId, success = false, reason = "user_not_assigned" });
                return Results.Json(new { success = false, message = assignmentError ?? "You are not assigned to this application." }, statusCode: 403);
            }

            var consent = await _consentProcessor.EvaluateAsync(userId, session.ClientId, session.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries), http.RequestAborted);
            if (consent.RequiresConsent && !consent.HasConsent)
            {
                _audit.Emit("qr.confirm", new { user_id = userId, client_id = session.ClientId, success = false, reason = "consent_required" });
                return Results.Json(new { success = false, message = "Sign in to this application in a browser once to grant consent, then use QR login." }, statusCode: 403);
            }

            // Build validation result for code generation
            var validationResult = new AuthorizeValidationResult(
                IsValid: true,
                ClientId: session.ClientId,
                RedirectUri: session.ReturnUrl,
                Scopes: session.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                Nonce: session.Nonce,
                CodeChallenge: session.CodeChallenge,
                CodeChallengeMethod: session.CodeChallengeMethod,
                State: session.State
            );

            _logger.LogInformation("QR confirm: validation result - RedirectUri={RedirectUri}, Scopes={Scopes}, HasChallenge={HasChallenge}",
                validationResult.RedirectUri,
                string.Join(",", validationResult.Scopes ?? Array.Empty<string>()),
                !string.IsNullOrEmpty(validationResult.CodeChallenge));

            // Generate authorization code
            _logger.LogInformation("QR confirm: calling IssueAsync...");
            var result = await _authCodeService.IssueAsync(validationResult, userId);
            _logger.LogInformation("QR confirm: IssueAsync returned ok={Ok}, hasCode={HasCode}, error={Error}",
                result.ok, !string.IsNullOrEmpty(result.code), result.error ?? "(none)");

            if (!result.ok || string.IsNullOrEmpty(result.code))
            {
                _logger.LogError("Failed to generate authorization code for QR session: ok={Ok}, error={Error}", result.ok, result.error);
                return Results.Json(new { success = false, message = result.error ?? "Failed to generate code" }, statusCode: 500);
            }

            // OIDC-16: populate auth_time, idp, acr, amr, mapped claims, and OP sid on the issued QR auth code.
            if (_metadataService is not null)
            {
                await _metadataService.PopulateMetadataAsync(http, result.code, http.RequestAborted);
            }

            _logger.LogInformation("QR confirm: auth code generated, updating session status...");

            // Update session
            if (!await _qrService.UpdateStatusAsync(sessionToken, QrSessionStatus.Authenticated, userId, result.code))
            {
                _logger.LogWarning("QR confirm rejected: session state changed concurrently for client {ClientId}", session.ClientId);
                return Results.Json(new { success = false, message = "This QR login request is no longer active." }, statusCode: 409);
            }

            _logger.LogInformation("QR login confirmed: user {UserId} for client {ClientId}",
                userId, session.ClientId);

            _audit.Emit("qr.confirm", new
            {
                user_id = userId,
                client_id = session.ClientId,
                session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
                success = true
            });

            return Results.Json(new
            {
                success = true,
                message = "Authentication confirmed. You may close this page."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error confirming QR login for client {ClientId}", session?.ClientId ?? "unknown");
            // The exception message can carry internal details, so it stays in the log.
            return Results.Json(new { success = false, message = "Server error." }, statusCode: 500);
        }
    }

    private async Task<bool> ValidatePostAsync(HttpContext http)
    {
        if (!HttpMethods.IsPost(http.Request.Method))
        {
            _logger.LogWarning("QR write refused: POST required");
            return false;
        }

        var antiforgery = http.RequestServices.GetRequiredService<IAntiforgery>();
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            _logger.LogWarning("QR write refused: invalid antiforgery token");
            return false;
        }

        return true;
    }

    public async Task<IResult> CancelAsync(HttpContext http)
    {
        if (!await ValidatePostAsync(http))
        {
            return Results.BadRequest(new { success = false, message = "Invalid request verification token." });
        }

        _logger.LogInformation("QR cancel called from {IP}", http.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        var form = await http.Request.ReadFormAsync();
        var sessionToken = form["sessionToken"].ToString();

        if (string.IsNullOrEmpty(sessionToken))
        {
            _logger.LogWarning("QR cancel rejected: missing session token");
            return Results.BadRequest(new { success = false, message = "Missing session token" });
        }

        _logger.LogDebug("Looking up QR session to cancel, hash {Hash}", CryptoHelper.ComputeSha256Hex(sessionToken));
        var session = await _qrService.GetSessionAsync(sessionToken);
        if (session is null)
        {
            _logger.LogWarning("QR cancel rejected: session not found");
            return Results.NotFound(new { success = false, message = "QR session not found." });
        }

        if (!QrInitiatorBinding.IsBound(http, session))
        {
            _logger.LogWarning("QR cancel refused: request is not from the initiating browser");
            _audit.Emit("qr.cancel.refused", new
            {
                session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
                reason = "initiator_mismatch"
            });
            return Results.Json(new { success = false, message = "This login was started in a different browser." }, statusCode: 403);
        }

        _logger.LogInformation("Cancelling QR session for client {ClientId}", session.ClientId);
        if (!await _qrService.UpdateStatusAsync(sessionToken, QrSessionStatus.Cancelled))
        {
            _logger.LogWarning("QR cancel failed: session could not be updated");
            return Results.Json(new { success = false, message = "Unable to cancel this login." }, statusCode: 409);
        }

        _audit.Emit("qr.cancel", new
        {
            session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
            source = "desktop"
        });

        return Results.Json(new { success = true });
    }

    public async Task<IResult> MobileLandingAsync(HttpContext http)
    {
        var sessionToken = http.Request.Query["session"].ToString();

        _logger.LogInformation("🔍 [QR Mobile Landing] Request from {IP}, Path: {Path}",
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            http.Request.Path);
        _logger.LogInformation("🔍 [QR Mobile Landing] Session token present: {HasSession}, Length: {Length}",
            !string.IsNullOrEmpty(sessionToken),
            sessionToken?.Length ?? 0);

        if (string.IsNullOrEmpty(sessionToken))
        {
            _logger.LogWarning("❌ [QR Mobile Landing] REJECTED: missing session parameter");
            return Results.BadRequest("Missing session parameter");
        }

        _logger.LogDebug("🔍 [QR Mobile Landing] Looking up QR session with hash {Hash}", CryptoHelper.ComputeSha256Hex(sessionToken));
        var session = await _qrService.GetSessionAsync(sessionToken);

        if (session is null)
        {
            _logger.LogWarning("❌ [QR Mobile Landing] Session not found for hash {Hash}", CryptoHelper.ComputeSha256Hex(sessionToken));
            return Results.NotFound("QR session not found");
        }

        if (session.ExpiresAt < DateTimeOffset.UtcNow)
        {
            _logger.LogWarning("❌ [QR Mobile Landing] Session expired for client {ClientId}", session.ClientId);
            return Results.BadRequest("This QR code has expired. Please scan a new code.");
        }

        if (session.Status == QrSessionStatus.Consumed)
        {
            _logger.LogWarning("❌ [QR Mobile Landing] Session already consumed for client {ClientId}", session.ClientId);
            return Results.BadRequest("This QR code has already been used.");
        }

        if (session.Status == QrSessionStatus.Cancelled)
        {
            _logger.LogWarning("❌ [QR Mobile Landing] Session cancelled for client {ClientId}", session.ClientId);
            return Results.BadRequest("Login cancelled. You may close this page.");
        }

        // Mark as scanned
        var mobileIp = http.Connection.RemoteIpAddress?.ToString();
        var mobileUserAgent = http.Request.Headers.UserAgent.ToString();
        _logger.LogInformation("✅ [QR Mobile Landing] Marking session as scanned for client {ClientId}", session.ClientId);
        await _qrService.MarkScannedAsync(sessionToken, mobileIp, mobileUserAgent);

        _audit.Emit("qr.session.scanned", new
        {
            session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
            mobile_ip = mobileIp,
            mobile_user_agent = mobileUserAgent
        });

        // Check if user is authenticated
        var isAuthenticated = http.User.Identity?.IsAuthenticated ?? false;
        _logger.LogInformation("🔍 [QR Mobile Landing] User authenticated: {IsAuthenticated}", isAuthenticated);

        if (!isAuthenticated)
        {
            // Redirect to login with return URL
            var returnUrl = $"/auth/qr-confirm?session={Uri.EscapeDataString(sessionToken)}";
            var ctx = await _continuationStore.StoreAsync(returnUrl, http.RequestAborted);
            var loginUrl = $"/login?ctx={Uri.EscapeDataString(ctx)}";
            _logger.LogInformation("➡️ [QR Mobile Landing] Redirecting to /login for QR flow");
            return Results.Redirect(loginUrl);
        }

        // User is authenticated, redirect to confirmation page
        var confirmUrl = $"/auth/qr-confirm?session={Uri.EscapeDataString(sessionToken)}";
        _logger.LogInformation("➡️ [QR Mobile Landing] User already authenticated, redirecting to /auth/qr-confirm");
        return Results.Redirect(confirmUrl);
    }

    /// <summary>
    /// Completes a platform QR login by signing in the user on the desktop browser.
    /// This is called when the mobile user has confirmed their identity.
    /// </summary>
    public async Task<IResult> CompleteAsync(HttpContext http, string sessionToken)
    {
        if (!HttpMethods.IsPost(http.Request.Method))
        {
            _logger.LogWarning("QR complete refused: completion requires POST");
            http.Response.Headers.Allow = "POST";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }

        if (!await ValidatePostAsync(http))
        {
            return Results.BadRequest(new { success = false, message = "Invalid request verification token." });
        }

        _logger.LogInformation("QR complete called for session {SessionHash}", CryptoHelper.ComputeSha256Hex(sessionToken));

        var session = await _qrService.GetSessionAsync(sessionToken);
        if (session is null)
        {
            _logger.LogWarning("QR complete: session not found");
            return Results.Redirect("/DiscoverTenant?error=session_not_found");
        }

        // H9: only the browser that started the login may be signed in by it.
        if (!QrInitiatorBinding.IsBound(http, session))
        {
            _logger.LogWarning("QR complete refused: request is not from the initiating browser");
            _audit.Emit("qr.complete.refused", new
            {
                client_id = session.ClientId,
                session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken),
                ip = http.Connection.RemoteIpAddress?.ToString(),
                reason = "initiator_mismatch"
            });
            return Results.Redirect("/DiscoverTenant?error=browser_mismatch");
        }

        // Only platform QR logins (local return URL) complete here; OAuth QR logins hand the code to the client.
        if (session.ReturnUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("QR complete refused: session belongs to an OAuth client flow");
            return Results.Redirect("/DiscoverTenant?error=not_authenticated");
        }

        if (session.ExpiresAt <= DateTimeOffset.UtcNow || session.Status != QrSessionStatus.Authenticated)
        {
            _logger.LogWarning("QR complete: session not authenticated, status={Status}", session.Status);
            return Results.Redirect("/DiscoverTenant?error=not_authenticated");
        }

        if (session.UserId is null)
        {
            _logger.LogWarning("QR complete: session has no user ID");
            return Results.Redirect("/DiscoverTenant?error=no_user");
        }

        // Get the user
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == session.UserId.Value);
        if (user is null)
        {
            _logger.LogWarning("QR complete: user {UserId} not found", session.UserId);
            return Results.Redirect("/DiscoverTenant?error=user_not_found");
        }

        if (!ActiveUserGate.IsActive(user))
        {
            _logger.LogWarning("QR complete: user {UserId} is deactivated", session.UserId);
            return Results.Redirect("/DiscoverTenant?error=user_not_found");
        }


        // Mark session as consumed (fails when the session has expired in the meantime)
        if (!await _qrService.UpdateStatusAsync(sessionToken, QrSessionStatus.Consumed, session.UserId, _qrService.GetAuthorizationCode(session)))
        {
            _logger.LogWarning("QR complete: session expired before completion");
            return Results.Redirect("/DiscoverTenant?error=session_expired");
        }

        QrInitiatorBinding.Clear(http, sessionToken);

        // Sign in the user on the desktop browser
        var authTime = DateTimeOffset.UtcNow;
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new("tenant_id", user.TenantId.ToString()),
            // Like the other sign-in paths: needed for max_age and for satisfying prompt=login on resumption.
            new(OidcConstants.Claims.AuthTime, authTime.ToUnixTimeSeconds().ToString())
        };

        if (!string.IsNullOrEmpty(user.Email))
        {
            claims.Add(new(ClaimTypes.Email, user.Email));
        }

        // Without the stamp the cookie validator ignores this session, so it would survive a password reset.
        var account = await http.RequestServices.GetRequiredService<IUserAccountService>()
            .FindForUserAsync(user, http.RequestAborted);
        if (!string.IsNullOrEmpty(account?.SecurityStamp))
        {
            claims.Add(new(SecurityStampCookieValidator.SecurityStampClaimType, account.SecurityStamp));
            claims.Add(new(UserClaimTypes.UserAccountId, account.Id.ToString()));
        }

        // F1: the sign-in starts the server-side OP session; its id travels in the cookie as the `sid`.
        await OpSessionSignIn.StartAsync(
            http,
            claims,
            user.Id,
            account?.Id,
            authTime,
            tenantId: user.TenantId,
            ct: http.RequestAborted);

        var identity = new ClaimsIdentity(claims, "QrLogin");
        var principal = new ClaimsPrincipal(identity);

        await http.SignInAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme, principal);

        _logger.LogInformation("QR login complete: user {UserId} signed in on desktop", user.Id);

        _audit.Emit("qr.complete", new
        {
            user_id = user.Id,
            username = user.Username,
            session_token_hash = CryptoHelper.ComputeSha256Hex(sessionToken)
        });

        // Redirect to the original return URL
        var returnUrl = session.ReturnUrl;

        // Ensure the URL is local to prevent Open Redirect vulnerabilities.
        // A valid local URL starts with '/' but not '//' or '/\'.
        if (string.IsNullOrEmpty(returnUrl) ||
            !returnUrl.StartsWith('/') ||
            returnUrl.StartsWith("//") ||
            returnUrl.StartsWith("/\\"))
        {
            returnUrl = "/";
        }

        returnUrl = AuthorizeReturnUrlHelper.ConsumePromptValues(returnUrl, "login", "select_account") ?? "/";

        return Results.LocalRedirect(returnUrl);
    }

    /// <summary>
    /// NOTE: This method is no longer used - the Razor Page at /auth/qr-confirm handles requests directly.
    /// It's kept here for interface compatibility but should not be called.
    /// </summary>
    public Task<IResult> ConfirmPageAsync(HttpContext http)
    {
        _logger.LogWarning("⚠️ ConfirmPageAsync called but is deprecated - Razor Page should handle /auth/qr-confirm directly");
        return Task.FromResult(Results.Redirect("/auth/qr-confirm") as IResult);
    }

    private string BuildCallbackUrl(QrLoginSession session)
    {
        var returnUrl = session.ReturnUrl;
        var separator = returnUrl.Contains('?') ? "&" : "?";

        var url = $"{returnUrl}{separator}code={Uri.EscapeDataString(_qrService.GetAuthorizationCode(session)!)}";

        if (!string.IsNullOrEmpty(session.State))
        {
            url += $"&state={Uri.EscapeDataString(session.State)}";
        }

        return url;
    }

    private static (string verifier, string challenge) GeneratePkce()
    {
        var bytes = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var verifier = Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        var challengeBytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.ASCII.GetBytes(verifier));
        var challenge = Convert.ToBase64String(challengeBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        return (verifier, challenge);
    }
}
