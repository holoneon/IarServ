<?php
declare(strict_types=1);

/*
 * Kittycat v1 inventory export endpoint. Requires PHP 8.4 (64-bit),
 * PDO MySQL and cURL. Place behind HTTPS. Never make the ROBUST private
 * asset port or the database publicly accessible.
 *
 * This is a privileged grid-to-grid backup credential, not a user API.
 * Configure only the avatars whose inventories Kittycat may read.
 * The asset privilege is intentionally grid-wide: nested asset references
 * require access to the grid asset namespace. Enable it only for a trusted
 * backup service. There is no public/anonymous or per-avatar asset API.
 */
$config = [
    // Generate with: php -r 'echo bin2hex(random_bytes(32)), PHP_EOL;'
    'api_key' => getenv('KITTYCAT_API_KEY') ?: 'CHANGE_ME',

    'db_host' => '127.0.0.1',
    'db_port' => 3306,
    'db_name' => 'robust',
    'db_user' => 'kittycat',
    'db_pass' => getenv('KITTYCAT_DB_PASSWORD') ?: 'CHANGE_ME',

    // A list of explicitly enrolled avatar UUIDs, or '*' for all avatars.
    // Empty means no avatar is enabled. Do not put passwords here.
    'allowed_avatars' => [],
    // Optional direct peer IP whitelist; empty uses API key authentication.
    'allowed_ips' => [],

    // Required for complete IAR backups. Enabling grants the trusted grid
    // backup credential read access to ALL assets by UUID, not only assets
    // referenced by the enrolled avatars.
    'allow_grid_asset_reads' => false,
    'asset_url' => 'http://127.0.0.1:8003',
    'asset_timeout' => 90,
    // Limit the entire ROBUST XML response, including base64 data.
    'asset_max_bytes' => 64 * 1024 * 1024,
];

ini_set('display_errors', '0');
header('Cache-Control: private, no-store, max-age=0');
header('X-Content-Type-Options: nosniff');

const ZERO_UUID = '00000000-0000-0000-0000-000000000000';
const FOLDER_COLS = 'folderID, agentID, parentFolderID, folderName, type, version';
const ITEM_COLS = 'inventoryID, assetID, assetType, invType, parentFolderID, avatarID, inventoryName, inventoryDescription, inventoryNextPermissions, inventoryCurrentPermissions, inventoryBasePermissions, inventoryEveryOnePermissions, inventoryGroupPermissions, salePrice, saleType, creationDate, groupID, groupOwned, flags, creatorID';

function reply(int $status, mixed $value): never {
    $body = json_encode($value, JSON_THROW_ON_ERROR | JSON_INVALID_UTF8_SUBSTITUTE);
    if (strlen($body) > 128 * 1024 * 1024) {
        http_response_code(413);
        header('Content-Type: application/json');
        echo '{"error":"snapshot exceeds configured response limit"}';
        exit;
    }
    http_response_code($status);
    header('Content-Type: application/json; charset=utf-8');
    echo $body;
    exit;
}

function fail(int $status, string $message): never {
    reply($status, ['error' => $message]);
}

function uuid(mixed $value): ?string {
    if (!is_string($value) ||
        !preg_match('/\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z/i', $value)) {
        return null;
    }
    return strtolower($value);
}

function dbUuid(mixed $value): string {
    if ($value === null || $value === '') return ZERO_UUID;
    $id = uuid($value);
    if ($id === null) throw new RuntimeException('Invalid UUID in database');
    return $id;
}

function asUInt(mixed $value): int {
    return (int)$value & 0xffffffff;
}

function asInt(mixed $value): int {
    $n = asUInt($value);
    return $n > 0x7fffffff ? $n - 0x100000000 : $n;
}

function folder(array $row): array {
    return [
        'id' => dbUuid($row['folderID']),
        'owner' => dbUuid($row['agentID']),
        'parentId' => dbUuid($row['parentFolderID']),
        'name' => (string)$row['folderName'],
        'type' => (int)$row['type'],
        'version' => asInt($row['version']),
    ];
}

function item(array $row): array {
    return [
        'id' => dbUuid($row['inventoryID']),
        'assetId' => dbUuid($row['assetID']),
        'assetType' => asInt($row['assetType']),
        'invType' => asInt($row['invType']),
        'folder' => dbUuid($row['parentFolderID']),
        'owner' => dbUuid($row['avatarID']),
        'name' => (string)$row['inventoryName'],
        'description' => (string)$row['inventoryDescription'],
        'nextPermissions' => asUInt($row['inventoryNextPermissions']),
        'currentPermissions' => asUInt($row['inventoryCurrentPermissions']),
        'basePermissions' => asUInt($row['inventoryBasePermissions']),
        'everyOnePermissions' => asUInt($row['inventoryEveryOnePermissions']),
        'groupPermissions' => asUInt($row['inventoryGroupPermissions']),
        'salePrice' => asInt($row['salePrice']),
        'saleType' => (int)$row['saleType'] & 0xff,
        'creationDate' => asInt($row['creationDate']),
        'groupId' => dbUuid($row['groupID']),
        'groupOwned' => (bool)(int)$row['groupOwned'],
        'flags' => asUInt($row['flags']),
        'creatorIdentification' => (string)$row['creatorID'],
    ];
}

function query(PDO $db, string $sql, array $args = []): PDOStatement {
    $stmt = $db->prepare($sql);
    $stmt->execute($args);
    return $stmt;
}

function connectDb(array $config): PDO {
    return new PDO(
        'mysql:host=' . $config['db_host'] . ';port=' . (int)$config['db_port'] .
        ';dbname=' . $config['db_name'] . ';charset=utf8mb4',
        $config['db_user'], $config['db_pass'],
        [
            PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION,
            PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_ASSOC,
            PDO::ATTR_EMULATE_PREPARES => false,
            PDO::ATTR_TIMEOUT => 10,
        ]
    );
}

function authorizedAvatar(string $id, string|array $allowed): bool {
    return $allowed === '*' || in_array($id, $allowed, true);
}

function assetProxy(array $config, string $id, bool $metadata): never {
    if ($config['allow_grid_asset_reads'] !== true) fail(403, 'asset reads disabled');
    $origin = rtrim($config['asset_url'], '/');
    $parts = parse_url($origin);
    if ($parts === false || !in_array($parts['scheme'] ?? '', ['http', 'https'], true) ||
        !isset($parts['host']) || isset($parts['user']) || isset($parts['pass']) ||
        isset($parts['query']) || isset($parts['fragment'])) {
        fail(503, 'invalid configured asset origin');
    }

    $temp = fopen('php://temp/maxmemory:2097152', 'w+b');
    if ($temp === false) fail(503, 'temporary storage unavailable');
    $length = 0;
    $max = (int)$config['asset_max_bytes'];
    $tooLarge = false;
    $ch = curl_init($origin . '/assets/' . $id . ($metadata ? '/metadata' : ''));
    curl_setopt_array($ch, [
        CURLOPT_PROTOCOLS_STR => 'http,https',
        CURLOPT_FOLLOWLOCATION => false,
        CURLOPT_PROXY => '',
        CURLOPT_CONNECTTIMEOUT => 10,
        CURLOPT_TIMEOUT => (int)$config['asset_timeout'],
        CURLOPT_SSL_VERIFYPEER => true,
        CURLOPT_SSL_VERIFYHOST => 2,
        CURLOPT_WRITEFUNCTION => static function ($ch, string $data) use ($temp, &$length, $max, &$tooLarge): int {
            if ($length + strlen($data) > $max) {
                $tooLarge = true;
                return 0;
            }
            $written = fwrite($temp, $data);
            if ($written === false) return 0;
            $length += $written;
            return $written;
        },
    ]);
    $ok = curl_exec($ch);
    $status = curl_getinfo($ch, CURLINFO_RESPONSE_CODE);
    curl_close($ch);

    if ($tooLarge) { fclose($temp); fail(413, 'asset exceeds response limit'); }
    if ($ok === false) { fclose($temp); fail(502, 'asset backend unavailable'); }
    if ($status === 404 || ($status === 200 && $length === 0)) {
        fclose($temp);
        fail(404, 'asset not found');
    }
    if ($status !== 200) { fclose($temp); fail(502, 'asset backend failed'); }
    if ($metadata) {
        fclose($temp);
        http_response_code(204);
        exit;
    }
    rewind($temp);
    header('Content-Type: application/xml');
    header('Content-Length: ' . $length);
    fpassthru($temp);
    fclose($temp);
    exit;
}

try {
    // Use the web server's HTTPS indication; never trust a client-supplied
    // X-Forwarded-Proto header. TLS terminators must set HTTPS in FastCGI.
    if (!in_array(strtolower((string)($_SERVER['HTTPS'] ?? '')), ['on', '1'], true)) {
        fail(403, 'HTTPS required');
    }
    if (($_SERVER['REQUEST_METHOD'] ?? '') !== 'GET') {
        header('Allow: GET');
        fail(405, 'method not allowed');
    }
    $key = $config['api_key'];
    if (!is_string($key) || !preg_match('/\A[0-9a-f]{64}\z/i', $key)) fail(503, 'not configured');
    $received = $_SERVER['HTTP_X_KITTYCAT_KEY'] ?? '';
    if (!is_string($received) || !hash_equals($key, $received)) fail(401, 'unauthorized');
    if ($config['allowed_ips'] !== [] &&
        !in_array($_SERVER['REMOTE_ADDR'] ?? '', $config['allowed_ips'], true)) fail(403, 'forbidden');

    $allowed = $config['allowed_avatars'];
    if ($allowed !== '*') {
        if (!is_array($allowed)) fail(503, 'invalid avatar configuration');
        $allowed = array_map('uuid', $allowed);
        if (in_array(null, $allowed, true) || in_array(ZERO_UUID, $allowed, true))
            fail(503, 'invalid avatar configuration');
        $allowed = array_values(array_unique($allowed));
    }

    $op = $_GET['op'] ?? 'capabilities';
    if (!is_string($op)) fail(400, 'invalid operation');
    if ($op === 'capabilities') {
        $db = connectDb($config);
        query($db, 'SELECT ' . FOLDER_COLS . ' FROM inventoryfolders LIMIT 0')->closeCursor();
        query($db, 'SELECT ' . ITEM_COLS . ' FROM inventoryitems LIMIT 0')->closeCursor();
        query($db, 'SELECT PrincipalID, FirstName, LastName FROM UserAccounts LIMIT 0')->closeCursor();
        reply(200, [
            'version' => 1, 'inventory' => true,
            'assetReadsEnabled' => $config['allow_grid_asset_reads'] === true,
        ]);
    }
    if (!in_array($op, ['root', 'inventory', 'creator', 'asset', 'asset-exists'], true))
        fail(404, 'unknown operation');
    $id = uuid($_GET['id'] ?? null);
    if ($id === null || $id === ZERO_UUID) fail(400, 'invalid UUID');

    if ($op === 'asset' || $op === 'asset-exists') {
        assetProxy($config, $id, $op === 'asset-exists');
    }
    if ($op === 'root' || $op === 'inventory') {
        if (!authorizedAvatar($id, $allowed)) fail(404, 'inventory not found');
    }
    $db = connectDb($config);
    if ($op === 'root') {
        $row = query($db,
            'SELECT ' . FOLDER_COLS . ' FROM inventoryfolders WHERE agentID = ? AND parentFolderID = ?
             ORDER BY (BINARY folderName = ?) DESC, folderID LIMIT 1',
            [$id, ZERO_UUID, 'My Inventory'])->fetch();
        if ($row === false) fail(404, 'inventory not found');
        reply(200, folder($row));
    }
    if ($op === 'inventory') {
        // Both tables are read in one repeatable-read transaction. No writes.
        $db->exec('SET TRANSACTION ISOLATION LEVEL REPEATABLE READ');
        $db->beginTransaction();
        $folders = [];
        $rows = query($db, 'SELECT ' . FOLDER_COLS . ' FROM inventoryfolders WHERE agentID = ? ORDER BY folderID', [$id]);
        foreach ($rows as $row) $folders[] = folder($row);
        $rows->closeCursor();
        $items = [];
        $rows = query($db, 'SELECT ' . ITEM_COLS . ' FROM inventoryitems WHERE avatarID = ? ORDER BY inventoryID', [$id]);
        foreach ($rows as $row) $items[] = item($row);
        $rows->closeCursor();
        $db->commit();
        reply(200, ['avatar' => $id, 'folders' => $folders, 'items' => $items]);
    }
    if ($op === 'creator') {
        // Only names and UUIDs. With a restricted avatar list, only return a
        // creator named in one of those inventories (or an enrolled avatar).
        if ($allowed !== '*' && !authorizedAvatar($id, $allowed)) {
            if ($allowed === []) fail(404, 'creator not found');
            $marks = implode(',', array_fill(0, count($allowed), '?'));
            $match = query($db,
                'SELECT 1 FROM inventoryitems WHERE avatarID IN (' . $marks . ')
                 AND (creatorID = ? OR creatorID LIKE ?) LIMIT 1',
                [...$allowed, $id, $id . ';%'])->fetchColumn();
            if ($match === false) fail(404, 'creator not found');
        }
        $row = query($db, 'SELECT PrincipalID, FirstName, LastName FROM UserAccounts WHERE PrincipalID = ? LIMIT 1', [$id])->fetch();
        if ($row === false) fail(404, 'creator not found');
        reply(200, [
            'principalId' => dbUuid($row['PrincipalID']),
            'firstName' => (string)$row['FirstName'],
            'lastName' => (string)$row['LastName'],
        ]);
    }
    fail(404, 'unknown operation');
} catch (Throwable $e) {
    // Never disclose SQL errors, database credentials or backend addresses.
    error_log('Kittycat: request failed (' . get_class($e) . ')');
    fail(500, 'backup endpoint failed');
}
