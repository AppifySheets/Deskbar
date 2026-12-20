# Sets up GitHub's CI webhook for Deskbar (Deskbar task 4c8b43d7): one organisation webhook on AppifySheets that posts
# every finished workflow run to the relay at https://report.deskbar.app/v1/github, which passes it on to every connected
# Deskbar (relay/src/ci.js, relay/README.md "CI news").
#
# WHAT IT DOES, in this order, so no delivery arrives before the relay can check it:
#   1. makes a new random webhook secret (32 bytes, hex) that never leaves this process except into GitHub;
#   2. stores it as the repository secret CI_WEBHOOK_SECRET of AppifySheets/Deskbar;
#   3. runs the Relay workflow, whose deploy copies that secret into the Worker (GITHUB_WEBHOOK_SECRET), and waits for it;
#   4. asks gh for the admin:org_hook scope (a browser sign-in, the only click), then creates the organisation webhook,
#      or updates the existing one to the new secret, for the workflow_run and check_suite events.
# Run it again at any time to rotate the secret: every step replaces what the last run left.
#
# Needs PowerShell 7.3 or newer (RandomNumberGenerator.Fill, and native arguments with quotes passed as written), gh
# signed in as an owner of AppifySheets, and a browser for step 4's sign-in. Run it on your own PC. The admin:org_hook
# scope is taken away from gh's token again at the end: the app sends that same token to the relay (CiNewsClient), so
# it should carry no more than it needs.
#Requires -Version 7.3
[CmdletBinding()]
param(
    [string]$Organisation = 'AppifySheets',
    [string]$Repository = 'AppifySheets/Deskbar',
    [string]$Url = 'https://report.deskbar.app/v1/github'
)
$ErrorActionPreference = 'Stop'

# 1. The secret: cryptographic random bytes as lowercase hex.
$bytes = [byte[]]::new(32)
[System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
$secret = -join ($bytes | ForEach-Object { $_.ToString('x2') })

# 2. The repository secret, read by relay.yml's deploy. --body, because a piped value would carry PowerShell's newline.
gh secret set CI_WEBHOOK_SECRET --repo $Repository --body $secret
if ($LASTEXITCODE -ne 0) { throw 'gh secret set failed' }
Write-Host 'Stored CI_WEBHOOK_SECRET.'

# 3. Deploy the relay so the Worker has the new secret before GitHub signs anything with it.
# The run is found by its creation time, so an older Relay run (a push or a pull request) is never the one waited on.
$dispatched = (Get-Date).ToUniversalTime().AddSeconds(-5)
gh workflow run relay.yml --repo $Repository --ref main
if ($LASTEXITCODE -ne 0) { throw 'could not start the Relay workflow' }
$run = $null
foreach ($try in 1..24) {
    Start-Sleep -Seconds 5
    $runs = gh run list --repo $Repository --workflow relay.yml --event workflow_dispatch --limit 5 --json databaseId,createdAt | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw 'gh run list failed' }
    $run = $runs | Where-Object { ([DateTimeOffset]$_.createdAt).UtcDateTime -ge $dispatched } | Select-Object -First 1 -ExpandProperty databaseId
    if ($run) { break }
}
if (-not $run) { throw 'the Relay run did not show up within two minutes' }
gh run watch $run --repo $Repository --exit-status | Out-Null
if ($LASTEXITCODE -ne 0) { throw "the Relay run failed: https://github.com/$Repository/actions/runs/$run" }
Write-Host "Relay deployed: https://github.com/$Repository/actions/runs/$run"

# 4. The organisation webhook. Creating one needs the admin:org_hook scope, which gh does not ask for by default.
$scopes = (gh auth status 2>&1 | Out-String)
if ($scopes -notmatch 'admin:org_hook') {
    gh auth refresh --hostname github.com --scopes admin:org_hook
    if ($LASTEXITCODE -ne 0) { throw 'gh auth refresh did not add admin:org_hook' }
}

$hook = @{
    name   = 'web'
    active = $true
    events = @('workflow_run', 'check_suite')
    config = @{ url = $Url; content_type = 'json'; secret = $secret; insecure_ssl = '0' }
} | ConvertTo-Json -Depth 4

$existing = gh api "orgs/$Organisation/hooks" --paginate --jq ".[] | select(.config.url == `"$Url`") | .id" | Select-Object -First 1
if ($LASTEXITCODE -ne 0) { throw 'could not list the organisation webhooks' }
if ($existing) {
    $hook | gh api "orgs/$Organisation/hooks/$existing" --method PATCH --input - | Out-Null
    Write-Host "Updated the webhook: https://github.com/organizations/$Organisation/settings/hooks/$existing"
} else {
    $created = $hook | gh api "orgs/$Organisation/hooks" --method POST --input - --jq '.id'
    Write-Host "Created the webhook: https://github.com/organizations/$Organisation/settings/hooks/$created"
}
if ($LASTEXITCODE -ne 0) { throw 'creating the webhook failed' }

# Give the scope back: gh's token is what the app shows the relay, and it needs no say over webhooks.
gh auth refresh --hostname github.com --remove-scopes admin:org_hook
Write-Host 'Done. GitHub sends a ping now; its Recent Deliveries tab should show it answered 200.'
