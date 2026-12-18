param(
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-z][a-z0-9-]{1,30}$')][string]$Name,
    [Parameter(Mandatory = $true)][ValidateRange(1024, 65535)][int]$Port,
    [ValidateSet('up', 'config', 'ps', 'stop')][string]$Action = 'up'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$digest = [Security.Cryptography.SHA256]::Create()
try {
    $hash = $digest.ComputeHash([Text.Encoding]::UTF8.GetBytes($root))
    $identity = ([BitConverter]::ToString($hash) -replace '-', '').Substring(0, 12).ToLowerInvariant()
}
finally {
    $digest.Dispose()
}
$project = "pim-dev-$Name-$identity"
$database = 'pim_test_' + $Name.Replace('-', '_')

$env:PIM_WORKTREE_DATABASE = $database
$env:PIM_WORKTREE_PORT = "$Port"
$env:PIM_WORKTREE_ROOT = $root
$configuration = Join-Path $PSScriptRoot 'worktree-compose.yml'

if ($Action -eq 'up') {
    # Docker Compose supplies a separate DNS namespace, database container and
    # volumes for each project. Only the API is published to the host.
    docker compose --project-directory $root --project-name $project -f $configuration up --build --wait --wait-timeout 120
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Output "$project http://127.0.0.1:$Port database=$database"
}
else {
    docker compose --project-directory $root --project-name $project -f $configuration $Action
    exit $LASTEXITCODE
}
