<?php
declare(strict_types=1);

const OIDC_UPSTREAMS = [
    'metadata' => 'https://mrwho.onrender.com/t/default/.well-known/openid-configuration',
    'token' => 'https://mrwho.onrender.com/t/default/token',
    'userinfo' => 'https://mrwho.onrender.com/t/default/userinfo',
];

const MAX_REQUEST_BODY_BYTES = 16384;

function sendSecurityHeaders(): void
{
    header('X-Content-Type-Options: nosniff');
    header('X-Frame-Options: DENY');
    header("Content-Security-Policy: frame-ancestors 'none'");
    header('Referrer-Policy: no-referrer');
    header('Cache-Control: no-store');
}

function respondJson(int $statusCode, array $payload): never
{
    http_response_code($statusCode);
    header('Content-Type: application/json; charset=utf-8');
    sendSecurityHeaders();
    echo json_encode($payload, JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE);
    exit;
}

function sanitizeHeaderValue(string $value): string
{
    return trim(str_replace(["\r", "\n", "\0"], '', $value));
}

if (!function_exists('curl_init')) {
    respondJson(500, ['title' => 'cURL is not available on this host.']);
}

$kind = isset($_GET['kind']) ? (string)$_GET['kind'] : '';
$upstreamUrl = OIDC_UPSTREAMS[$kind] ?? null;

if ($upstreamUrl === null) {
    respondJson(400, ['title' => 'Unsupported proxy request.']);
}

$requestMethod = $_SERVER['REQUEST_METHOD'] ?? 'GET';
if ($kind === 'token' && $requestMethod !== 'POST') {
    respondJson(405, ['title' => 'Token proxy only supports POST.']);
}

if (($kind === 'metadata' || $kind === 'userinfo') && $requestMethod !== 'GET') {
    respondJson(405, ['title' => 'This proxy endpoint only supports GET.']);
}

$headers = ['Accept: application/json'];
$requestBody = null;

if ($kind === 'userinfo') {
    $authorizationHeader = sanitizeHeaderValue((string)($_SERVER['HTTP_AUTHORIZATION'] ?? ''));
    if ($authorizationHeader !== '' && preg_match('/[\x00-\x1F\x7F]/', $authorizationHeader) === 0) {
        $headers[] = 'Authorization: ' . $authorizationHeader;
    }
}

if ($kind === 'token') {
    $contentTypeHeader = sanitizeHeaderValue((string)($_SERVER['CONTENT_TYPE'] ?? ''));
    if ($contentTypeHeader !== '' && preg_match('/^application\/x-www-form-urlencoded(?:\s*;\s*charset=[A-Za-z0-9._-]+)?$/i', $contentTypeHeader) === 1) {
        $headers[] = 'Content-Type: ' . $contentTypeHeader;
    } else {
        $headers[] = 'Content-Type: application/x-www-form-urlencoded';
    }

    $inputStream = fopen('php://input', 'rb');
    if ($inputStream === false) {
        respondJson(400, ['title' => 'Failed to read request body.']);
    }
    $requestBody = stream_get_contents($inputStream, MAX_REQUEST_BODY_BYTES + 1);
    fclose($inputStream);
    if ($requestBody === false || strlen($requestBody) > MAX_REQUEST_BODY_BYTES) {
        respondJson(413, ['title' => 'Request body exceeds maximum allowed size.']);
    }
}

$curlHandle = curl_init($upstreamUrl);
if ($curlHandle === false) {
    respondJson(500, ['title' => 'Failed to initialize upstream request.']);
}

curl_setopt_array($curlHandle, [
    CURLOPT_RETURNTRANSFER => true,
    CURLOPT_FOLLOWLOCATION => false,
    CURLOPT_PROTOCOLS => CURLPROTO_HTTPS,
    CURLOPT_REDIR_PROTOCOLS => CURLPROTO_HTTPS,
    CURLOPT_SSL_VERIFYPEER => true,
    CURLOPT_SSL_VERIFYHOST => 2,
    CURLOPT_TIMEOUT => 30,
    CURLOPT_CUSTOMREQUEST => $requestMethod,
    CURLOPT_HTTPHEADER => $headers,
    CURLOPT_POSTFIELDS => $requestMethod === 'POST' ? $requestBody : null,
]);

$responseBody = curl_exec($curlHandle);
if ($responseBody === false) {
    curl_close($curlHandle);
    respondJson(502, ['title' => 'Upstream OIDC request failed.']);
}

$statusCode = (int)curl_getinfo($curlHandle, CURLINFO_RESPONSE_CODE);
curl_close($curlHandle);

http_response_code($statusCode > 0 ? $statusCode : 502);
header('Content-Type: application/json; charset=utf-8');
sendSecurityHeaders();
echo $responseBody;