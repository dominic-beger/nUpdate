<?php
/*
 * nUpdate transfer script, protocol version 1. Exported by nUpdate Administration; do not edit by hand.
 *
 * Upload it together with nupdate-transfer.config.php into the folder your update URL points to. nUpdate
 * Administration then publishes packages through it over HTTPS. Every request needs the transfer secret, as
 * "Authorization: Bearer <secret>" or as "X-nUpdate-Secret: <secret>"; the configuration only holds its SHA-256 hash.
 *
 * Operations (?operation=...), paths relative to this folder with "/" as separator:
 *   GET  info                                            -> {"api","version","php","maxChunkSize"}
 *   GET  exists         path                             -> {"type":"file"|"directory"|null}
 *   GET  list           path, recursive (0 or 1)         -> {"items":[{"name","path","size","modified","type"}]}
 *   POST mkdir          path                             -> 204
 *   POST delete         path                             -> 204
 *   POST rmdir          path                             -> 204
 *   POST rename         path, to                         -> 204
 *   GET  download       path                             -> the file
 *   POST upload-chunk   upload, offset; the raw bytes    -> {"received"}
 *   GET  upload-status  upload                           -> {"received"}
 *   POST upload-finish  upload, path, size, sha256       -> 204
 *
 * Only .zip and .json files are written, plus nupdate-statistics.php and its configuration; names starting with a dot,
 * names with a PHP-like part and paths outside this folder are refused, and the script never touches its own files.
 * Errors are {"error":{"code":"...","message":"..."}}.
 */

declare(strict_types=1);

const NUPDATE_TRANSFER_VERSION = 1;
const NUPDATE_TRANSFER_MAX_CHUNK = 8388608;
const NUPDATE_TRANSFER_WORK = '.nupdate-transfer';
const NUPDATE_TRANSFER_OWN_FILES = ['nupdate-transfer.php', 'nupdate-transfer.config.php'];
const NUPDATE_TRANSFER_STATISTICS_FILES = ['nupdate-statistics.php', 'nupdate-statistics.config.php'];
const NUPDATE_TRANSFER_EXECUTABLE = ['php', 'php3', 'php4', 'php5', 'php6', 'php7', 'php8', 'phtml', 'pht', 'phps',
    'phar', 'cgi', 'pl', 'py', 'shtml', 'asp', 'aspx', 'jsp'];

// A warning in the response would send the headers early, so an error could no longer change the status code.
if (function_exists('ini_set')) {
    ini_set('display_errors', '0');
}
header('X-nUpdate-Transfer-Version: ' . NUPDATE_TRANSFER_VERSION);
header('Cache-Control: no-store');
header('X-Content-Type-Options: nosniff');

$root = realpath(__DIR__);
if ($root === false) {
    fail(500, 'io_error', 'The folder of the script cannot be resolved.');
}

$configFile = __DIR__ . '/nupdate-transfer.config.php';
if (!is_file($configFile)) {
    fail(500, 'configuration_missing', 'nupdate-transfer.config.php is missing.');
}
require $configFile;
if (!isset($nupdateTransferSecretHash) || !is_string($nupdateTransferSecretHash)
    || preg_match('/^[0-9a-f]{64}$/', $nupdateTransferSecretHash) !== 1) {
    fail(500, 'configuration_missing', 'nupdate-transfer.config.php does not define $nupdateTransferSecretHash.');
}
authenticate($nupdateTransferSecretHash);

$method = strtoupper((string)($_SERVER['REQUEST_METHOD'] ?? 'GET'));
$operation = parameter('operation');
switch ($operation) {
    case 'info':
        requireMethod($method, 'GET');
        removeStaleUploads();
        respond([
            'api' => 'nupdate-transfer',
            'version' => NUPDATE_TRANSFER_VERSION,
            'php' => PHP_VERSION,
            'maxChunkSize' => maxChunkSize(),
        ]);
        break;
    case 'exists':
        requireMethod($method, 'GET');
        $path = resolve(segments(parameter('path')));
        respond(['type' => is_dir($path) ? 'directory' : (is_file($path) ? 'file' : null)]);
        break;
    case 'list':
        requireMethod($method, 'GET');
        $segments = segments(parameter('path'));
        $path = resolve($segments);
        if (!is_dir($path)) {
            fail(404, 'not_found', 'The directory does not exist.');
        }
        $items = [];
        listDirectory($path, implode('/', $segments), parameter('recursive') === '1', $items);
        respond(['items' => $items]);
        break;
    case 'mkdir':
        requireMethod($method, 'POST');
        $path = resolve(segments(parameter('path')));
        if (file_exists($path) && !is_dir($path)) {
            fail(409, 'not_a_directory', 'A file of that name exists.');
        }
        if (!is_dir($path) && !mkdir($path, 0755, true) && !is_dir($path)) {
            fail(500, 'io_error', 'The directory could not be created.');
        }
        noContent();
        break;
    case 'delete':
        requireMethod($method, 'POST');
        $segments = changeableSegments(parameter('path'));
        $path = resolve($segments);
        if (is_dir($path) && !is_link($path)) {
            fail(409, 'is_directory', 'The path is a directory.');
        }
        if ((file_exists($path) || is_link($path)) && !unlink($path)) {
            fail(500, 'io_error', 'The file could not be deleted.');
        }
        noContent();
        break;
    case 'rmdir':
        requireMethod($method, 'POST');
        $path = resolve(changeableSegments(parameter('path')));
        if (is_link($path)) {
            if (!unlink($path)) {
                fail(500, 'io_error', 'The link could not be deleted.');
            }
        } elseif (is_dir($path)) {
            removeTree($path);
        } elseif (file_exists($path)) {
            fail(409, 'not_a_directory', 'The path is a file.');
        }
        noContent();
        break;
    case 'rename':
        requireMethod($method, 'POST');
        $from = changeableSegments(parameter('path'));
        $to = changeableSegments(parameter('to'));
        $fromPath = resolve($from);
        $toPath = resolve($to);
        if (!file_exists($fromPath) && !is_link($fromPath)) {
            fail(404, 'not_found', 'The path does not exist.');
        }
        if ((!is_dir($fromPath) || is_link($fromPath)) && (!isDataFile($from) || !isDataFile($to))) {
            fail(403, 'forbidden_name', 'Only .zip and .json files can be renamed.');
        }
        if (!is_dir(dirname($toPath))) {
            fail(404, 'not_found', 'The target directory does not exist.');
        }
        if (!rename($fromPath, $toPath)) {
            fail(500, 'io_error', 'The path could not be renamed.');
        }
        noContent();
        break;
    case 'download':
        requireMethod($method, 'GET');
        $segments = changeableSegments(parameter('path'));
        if (!isDataFile($segments)) {
            fail(403, 'forbidden_name', 'Only .zip and .json files can be downloaded.');
        }
        $path = resolve($segments);
        if (is_link($path) || !is_file($path)) {
            fail(404, 'not_found', 'The file does not exist.');
        }
        header('Content-Type: application/octet-stream');
        header('Content-Length: ' . (string)filesize($path));
        readfile($path);
        exit;
    case 'upload-chunk':
        requireMethod($method, 'POST');
        $part = uploadFile(true);
        $offset = integerParameter('offset');
        clearstatcache();
        $received = is_file($part) ? (int)filesize($part) : 0;
        if ($offset !== $received) {
            fail(409, 'offset_mismatch', "The upload has $received bytes, not $offset.", ['received' => $received]);
        }
        $expected = isset($_SERVER['CONTENT_LENGTH']) && $_SERVER['CONTENT_LENGTH'] !== ''
            ? (int)$_SERVER['CONTENT_LENGTH'] : -1;
        if ($expected > maxChunkSize()) {
            fail(413, 'chunk_too_large', 'The chunk is larger than ' . maxChunkSize() . ' bytes; send smaller chunks.');
        }
        $input = fopen('php://input', 'rb');
        $output = fopen($part, 'ab');
        if ($input === false || $output === false) {
            fail(500, 'io_error', 'The upload could not be stored.');
        }
        $written = stream_copy_to_stream($input, $output);
        fclose($input);
        fclose($output);
        if ($written === false || ($expected >= 0 && $written !== $expected)) {
            // The body was cut short, by the web server or a proxy; take back what arrived and ask for smaller chunks.
            $handle = fopen($part, 'r+b');
            if ($handle !== false) {
                ftruncate($handle, $received);
                fclose($handle);
            }
            fail(413, 'chunk_too_large', 'The chunk did not arrive completely; send smaller chunks.');
        }
        respond(['received' => $received + $written]);
        break;
    case 'upload-status':
        requireMethod($method, 'GET');
        $part = uploadFile(false);
        clearstatcache();
        respond(['received' => is_file($part) ? (int)filesize($part) : 0]);
        break;
    case 'upload-finish':
        requireMethod($method, 'POST');
        $part = uploadFile(false);
        $segments = changeableSegments(parameter('path'));
        if (!isDataFile($segments) && !isStatisticsFile($segments)) {
            fail(403, 'forbidden_name', 'Only .zip and .json files and the statistics script can be uploaded.');
        }
        $size = integerParameter('size');
        $hash = strtolower(parameter('sha256'));
        if (preg_match('/^[0-9a-f]{64}$/', $hash) !== 1) {
            fail(400, 'invalid_request', 'sha256 must be 64 hexadecimal digits.');
        }
        if (!is_file($part)) {
            fail(404, 'unknown_upload', 'The upload does not exist.');
        }
        if (function_exists('set_time_limit')) { // shared hosts often disable it
            @set_time_limit(300);
        }
        clearstatcache();
        if ((int)filesize($part) !== $size || !hash_equals($hash, (string)hash_file('sha256', $part))) {
            @unlink($part);
            fail(422, 'checksum_mismatch', 'The uploaded file does not match its size and SHA-256.');
        }
        $path = resolve($segments);
        if (is_dir($path) && !is_link($path)) {
            fail(409, 'is_directory', 'A directory of that name exists.');
        }
        $parent = dirname($path);
        if (!is_dir($parent) && !mkdir($parent, 0755, true) && !is_dir($parent)) {
            fail(500, 'io_error', 'The directory could not be created.');
        }
        if (!rename($part, $path)) {
            fail(500, 'io_error', 'The file could not be moved into place.');
        }
        if (function_exists('chmod')) {
            @chmod($path, 0644);
        }
        noContent();
        break;
    default:
        fail(400, 'unknown_operation', 'Unknown operation.');
}

function authenticate(string $secretHash): void
{
    $candidates = [];
    $header = $_SERVER['HTTP_X_NUPDATE_SECRET'] ?? '';
    if (is_string($header) && $header !== '') {
        $candidates[] = $header;
    }
    $authorization = $_SERVER['HTTP_AUTHORIZATION'] ?? $_SERVER['REDIRECT_HTTP_AUTHORIZATION'] ?? '';
    if ($authorization === '' && function_exists('apache_request_headers')) {
        $headers = apache_request_headers();
        if (is_array($headers)) {
            $authorization = $headers['Authorization'] ?? $headers['authorization'] ?? '';
        }
    }
    if (is_string($authorization) && preg_match('/^Bearer\s+(\S+)$/i', $authorization, $matches) === 1) {
        $candidates[] = $matches[1];
    }
    foreach ($candidates as $candidate) {
        if (hash_equals($secretHash, hash('sha256', $candidate))) {
            return;
        }
    }
    fail(401, 'unauthorized', 'Invalid or missing transfer secret.');
}

function parameter(string $name): string
{
    $value = $_GET[$name] ?? '';
    if (!is_string($value)) {
        fail(400, 'invalid_request', "The parameter $name is not a single value.");
    }
    return $value;
}

function integerParameter(string $name): int
{
    $value = parameter($name);
    if (preg_match('/^[0-9]{1,18}$/', $value) !== 1) {
        fail(400, 'invalid_request', "The parameter $name is not a number.");
    }
    return (int)$value;
}

function requireMethod(string $actual, string $allowed): void
{
    if ($actual !== $allowed) {
        header('Allow: ' . $allowed);
        fail(405, 'method_not_allowed', "Use $allowed for this operation.");
    }
}

/** Splits a relative path into its names, refusing everything that could leave this folder or reach hidden files. */
function segments(string $path): array
{
    if ($path === '') {
        return [];
    }
    if (preg_match('/[\x00-\x1f\x7f\\\\:]/', $path) === 1 || $path[0] === '/' || preg_match('//u', $path) !== 1) {
        fail(400, 'invalid_path', 'The path contains a backslash, a colon or a control character, is not UTF-8, or is absolute.');
    }
    $segments = explode('/', $path);
    foreach ($segments as $segment) {
        if ($segment === '' || $segment === '.' || $segment === '..') {
            fail(400, 'invalid_path', 'The path contains an empty, "." or ".." segment.');
        }
        // Windows drops a trailing dot or space, so "nupdate-transfer.php." would name the script itself.
        if (substr($segment, -1) === '.' || substr($segment, -1) === ' ') {
            fail(400, 'invalid_path', 'Names cannot end with a dot or a space.');
        }
        if ($segment[0] === '.') {
            fail(403, 'forbidden_name', 'Names starting with a dot are not allowed.');
        }
    }
    return $segments;
}

/** Like segments, for paths that are changed: never the root and never the script's own files. */
function changeableSegments(string $path): array
{
    $segments = segments($path);
    if ($segments === []) {
        fail(403, 'protected', 'The folder of the script cannot be changed.');
    }
    $ownFiles = array_merge(NUPDATE_TRANSFER_OWN_FILES, [strtolower(basename(__FILE__))]);
    if (count($segments) === 1 && in_array(strtolower($segments[0]), $ownFiles, true)) {
        fail(403, 'protected', 'The files of the transfer script cannot be changed.');
    }
    return $segments;
}

/** The absolute path; its real location, or that of its deepest existing parent, has to be inside this folder. */
function resolve(array $segments): string
{
    global $root;
    $path = $root . ($segments === [] ? '' : '/' . implode('/', $segments));
    $probe = $path;
    while (!file_exists($probe) && !is_link($probe) && $probe !== $root) {
        $probe = dirname($probe);
    }
    $real = realpath($probe);
    if ($real === false || ($real !== $root && strpos($real, $root . DIRECTORY_SEPARATOR) !== 0)) {
        fail(403, 'outside_root', 'The path leads outside the folder of the script.');
    }
    return $path;
}

/** A .zip or .json file whose name has no part a web server could execute (x.php.zip runs as PHP on some hosts). */
function isDataFile(array $segments): bool
{
    $parts = explode('.', strtolower($segments[count($segments) - 1]));
    if (count($parts) < 2 || !in_array($parts[count($parts) - 1], ['zip', 'json'], true)) {
        return false;
    }
    foreach (array_slice($parts, 1) as $part) {
        if (in_array($part, NUPDATE_TRANSFER_EXECUTABLE, true)) {
            return false;
        }
    }
    return true;
}

function isStatisticsFile(array $segments): bool
{
    return count($segments) === 1 && in_array($segments[0], NUPDATE_TRANSFER_STATISTICS_FILES, true);
}

function listDirectory(string $directory, string $relative, bool $recursive, array &$items): void
{
    $entries = scandir($directory);
    if ($entries === false) {
        fail(500, 'io_error', 'The directory could not be read.');
    }
    foreach ($entries as $entry) {
        // Hidden names, and names that are no UTF-8 and so could not be asked for again
        if ($entry === '' || $entry[0] === '.' || preg_match('//u', $entry) !== 1) {
            continue;
        }
        $full = $directory . '/' . $entry;
        $path = $relative === '' ? $entry : $relative . '/' . $entry;
        $type = is_link($full) ? 'other' : (is_dir($full) ? 'directory' : (is_file($full) ? 'file' : 'other'));
        $stat = lstat($full);
        $items[] = [
            'name' => $entry,
            'path' => $path,
            'size' => $type === 'file' && $stat !== false ? $stat['size'] : 0,
            'modified' => $stat !== false ? $stat['mtime'] : null,
            'type' => $type,
        ];
        if ($recursive && $type === 'directory') {
            listDirectory($full, $path, true, $items);
        }
    }
}

/** Deletes a directory with everything below it; links are removed, never followed. */
function removeTree(string $directory): void
{
    $entries = scandir($directory);
    if ($entries === false) {
        fail(500, 'io_error', 'The directory could not be read.');
    }
    foreach ($entries as $entry) {
        if ($entry === '.' || $entry === '..') {
            continue;
        }
        $full = $directory . '/' . $entry;
        if (is_dir($full) && !is_link($full)) {
            removeTree($full);
        } elseif (!unlink($full)) {
            fail(500, 'io_error', 'A file could not be deleted.');
        }
    }
    if (!rmdir($directory)) {
        fail(500, 'io_error', 'The directory could not be deleted.');
    }
}

/** The temporary file of an upload in the working folder, which is created on first use. */
function uploadFile(bool $create): string
{
    global $root;
    $id = parameter('upload');
    if (preg_match('/^[0-9a-f]{32}$/', $id) !== 1) {
        fail(400, 'invalid_request', 'upload must be 32 hexadecimal digits.');
    }
    $directory = $root . '/' . NUPDATE_TRANSFER_WORK . '/uploads';
    if ($create && !is_dir($directory)) {
        if (!mkdir($directory, 0700, true) && !is_dir($directory)) {
            fail(500, 'io_error', 'The working folder could not be created.');
        }
        file_put_contents($root . '/' . NUPDATE_TRANSFER_WORK . '/.htaccess',
            "<IfModule mod_authz_core.c>\nRequire all denied\n</IfModule>\n<IfModule !mod_authz_core.c>\nDeny from all\n</IfModule>\n");
        // Where .htaccess files do not apply, empty index files at least keep the names of the uploads from being listed.
        file_put_contents($root . '/' . NUPDATE_TRANSFER_WORK . '/index.html', '');
        file_put_contents($directory . '/index.html', '');
    }
    return $directory . '/' . $id . '.part';
}

/** Uploads that were never finished are removed after a day. */
function removeStaleUploads(): void
{
    global $root;
    $files = glob($root . '/' . NUPDATE_TRANSFER_WORK . '/uploads/*.part');
    foreach ($files === false ? [] : $files as $file) {
        $modified = filemtime($file);
        if ($modified !== false && $modified < time() - 86400) {
            @unlink($file);
        }
    }
}

/** The largest chunk a request can carry: post_max_size minus room for headers, at most 8 MiB. */
function maxChunkSize(): int
{
    $value = function_exists('ini_get') ? trim((string)ini_get('post_max_size')) : '';
    if ($value === '') {
        return NUPDATE_TRANSFER_MAX_CHUNK;
    }
    $bytes = (int)$value;
    switch (strtolower(substr($value, -1))) {
        case 'g':
            $bytes *= 1024;
            // no break
        case 'm':
            $bytes *= 1024;
            // no break
        case 'k':
            $bytes *= 1024;
    }
    if ($bytes <= 0) {
        return NUPDATE_TRANSFER_MAX_CHUNK;
    }
    return min(NUPDATE_TRANSFER_MAX_CHUNK, $bytes > 131072 ? $bytes - 65536 : intdiv($bytes, 2));
}

function respond(array $data): void
{
    header('Content-Type: application/json; charset=utf-8');
    echo json($data);
    exit;
}

function json(array $data): string
{
    $json = json_encode($data, JSON_UNESCAPED_SLASHES | JSON_INVALID_UTF8_SUBSTITUTE);
    if ($json === false) {
        http_response_code(500);
        return '{"error":{"code":"io_error","message":"The answer could not be encoded."}}';
    }
    return $json;
}

function noContent(): void
{
    http_response_code(204);
    exit;
}

function fail(int $status, string $code, string $message, array $extra = []): void
{
    http_response_code($status);
    header('Content-Type: application/json; charset=utf-8');
    echo json(['error' => array_merge(['code' => $code, 'message' => $message], $extra)]);
    exit;
}
