# Submits the newest Deskbar Store package to Partner Center when the Store is behind and nothing
# is already pending there. Run by .github/workflows/store-submit.yml after every release, once a
# day as a catch-up, and by hand. The rules it follows live in StoreSubmission.psm1, with tests.
#
# Steps:
#   1. Find the newest Store package the Release workflow has built (a workflow artifact named
#      Deskbar-<version>-store.msix, from a run that succeeded, so it passed store-smoke too).
#   2. Ask Partner Center's submission API what the app has: a pending submission and its status,
#      and the version of the last published one.
#   3. Decide (Get-StoreSubmitDecision): submit, skip (exit 0) or fail (exit 1, a person is
#      needed, and GitHub emails about a failed run).
#   4. To submit: msstore publish --noCommit uploads the package into a fresh draft copied from
#      the last published submission; the draft is edited to go live by itself and to drop the
#      old package (Set-StoreSubmissionForUpdate); then it is committed. Certification takes hours
#      to days, so this does not wait for it; the next run reports a failure if there is one.
#
# Environment:
#   STORE_TENANT_ID, STORE_CLIENT_ID, STORE_CLIENT_SECRET, STORE_SELLER_ID
#                    the Entra app Partner Center trusts with the Manager role
#   GH_TOKEN         for gh: listing artifacts and runs, downloading the package
#   GITHUB_REPOSITORY  owner/repo, set by Actions
#   DRY_RUN          'true' to stop after the decision, uploading nothing
#   STORE_PRICE_ID   the base price tier msstore publish sets, e.g. Tier1120 (US$18.99) or Free (a
#                    free listing; the trial is then dropped too, see Set-StoreSubmissionForUpdate). Required:
#                    Deskbar is priced through a Partner Center market group, so the submission API
#                    reports its price as 'Base', and msstore refuses to pass that back (measured on
#                    the first real run, 2026-11-03) rather than risk resetting the app to free.
#   NO_COMMIT        'true' to stop with the edited draft saved but not submitted, so the price and
#                    the package can be checked in Partner Center first; the next run then fails on
#                    the open draft until it is submitted or deleted there
#   DISCARD_DRAFT    'true' to delete an open draft (PendingCommit) before deciding, for a draft
#                    nobody wants any more, such as one a failed run left behind before this script
#                    cleaned up after itself. Never anything in certification or failed. A dry run
#                    only says it would.
#
# Partner Center fails a call now and then for no reason of ours, so every call to it except the
# upload is tried up to three times (Invoke-StoreRetry). If a step fails after the upload has made
# a draft, the draft is deleted before the run fails: a draft left open stops every later run (one
# did, from 2026-11-28 to 2026-12-01), while without it the next release simply tries again.
param(
    # The Store ID of Deskbar's listing (Partner Center, Product identity).
    [string] $AppId = '9PJX26NGFPNF'
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'StoreSubmission.psm1') -Force

# Everything worth reading afterwards goes to the run's summary page as well as the log.
function Write-Summary([string] $Line) {
    Write-Host $Line
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $Line }
}

# A native command that must succeed: its exit code is checked, since $ErrorActionPreference does
# not cover native programs in Windows PowerShell or in PowerShell 7 before 7.4.
function Invoke-Checked([string] $What, [scriptblock] $Command) {
    $output = & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed with exit code $LASTEXITCODE`n$($output -join "`n")" }
    $output
}

$repo = $env:GITHUB_REPOSITORY

# --- 1. The newest Store package from a successful Release run -----------------------------------

# Successful Release runs, so a package whose run failed (its store-smoke install, say) is never
# submitted. 100 runs reach well past the artifacts' 90-day retention at the current pace.
$okRuns = Invoke-Checked 'Listing Release runs' {
    gh api "repos/$repo/actions/workflows/release.yml/runs?status=success&per_page=100" --jq '.workflow_runs[].id'
}
$okRuns = @($okRuns | ForEach-Object { [long]$_ })

$artifacts = Invoke-Checked 'Listing artifacts' {
    gh api "repos/$repo/actions/artifacts?per_page=100" --paginate `
        --jq '.artifacts[] | {Name: .name, Expired: .expired, RunId: .workflow_run.id}'
}
$artifacts = @($artifacts | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $okRuns -contains [long]$_.RunId })

$candidate = Select-StoreCandidate $artifacts
if (-not $candidate) {
    Write-Summary 'No Store package from a successful Release run is left to submit. Nothing to do.'
    exit 0
}
Write-Summary "Newest Store package: $($candidate.Name), from Release run $($candidate.RunId)."

# --- 2. What Partner Center has ------------------------------------------------------------------

# A token for the submission API, from the Entra app's client credentials, into $script:headers.
# It lasts about an hour. Taken once here and again before a cleanup, which may come after a slow
# upload, so a draft is never left open just because the first token ran out.
function Connect-PartnerCenter {
    $token = (Invoke-StoreRetry 'Getting a token' {
            Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$env:STORE_TENANT_ID/oauth2/token" -Body @{
                grant_type    = 'client_credentials'
                client_id     = $env:STORE_CLIENT_ID
                client_secret = $env:STORE_CLIENT_SECRET
                resource      = 'https://manage.devcenter.microsoft.com'
            }
        }).access_token
    $script:headers = @{ Authorization = "Bearer $token" }
}
Connect-PartnerCenter
$api = "https://manage.devcenter.microsoft.com/v1.0/my/applications/$AppId"

# A GET against the submission API, tried again when Partner Center fails it.
function Get-PartnerCenter([string] $What, [string] $Uri) {
    Invoke-StoreRetry $What { Invoke-RestMethod -Uri $Uri -Headers $headers }
}

# The status of the app's pending submission, or empty when there is none.
function Get-PendingStatus {
    $current = Get-PartnerCenter 'Reading the app' $api
    if (-not $current.pendingApplicationSubmission) { return '' }
    (Get-PartnerCenter 'Reading the pending submission' "$api/submissions/$($current.pendingApplicationSubmission.id)").status
}

# Deletes the app's pending submission if, and only if, it is a draft (PendingCommit): anything
# further along (committing, in certification, failed) is left for a person. $Why goes into the
# summary. Returns whether no submission is pending afterwards: true when the draft was deleted or
# there was none, false when something further along is still there.
function Remove-OpenDraft([string] $Why) {
    Connect-PartnerCenter
    $current = Get-PartnerCenter 'Reading the app' $api
    if (-not $current.pendingApplicationSubmission) { return $true }
    $id = $current.pendingApplicationSubmission.id
    $submission = Get-PartnerCenter 'Reading the pending submission' "$api/submissions/$id"
    if ($submission.status -ne 'PendingCommit') {
        Write-Summary "The pending submission $id is $($submission.status), not a draft, so it is left alone."
        return $false
    }
    # A retry that finds the draft gone (404) means an earlier try deleted it and only its answer
    # was lost, so that counts as deleted rather than as a failure.
    # A hashtable, because the scriptblock runs in a scope of its own: a plain counter would be
    # copied, not counted, on every try.
    $tries = @{ Count = 0 }
    Invoke-StoreRetry 'Deleting the draft' {
        $tries.Count++
        try { Invoke-RestMethod -Method Delete -Uri "$api/submissions/$id" -Headers $headers }
        catch { if ($tries.Count -gt 1 -and [int]$_.Exception.Response.StatusCode -eq 404) { return }; throw }
    } | Out-Null
    Write-Summary "Deleted the draft submission $id ($Why)."
    $true
}

$app = Get-PartnerCenter 'Reading the app' $api

$pendingStatus = ''
$pendingDetails = ''
if ($app.pendingApplicationSubmission) {
    $pending = Get-PartnerCenter 'Reading the pending submission' "$api/submissions/$($app.pendingApplicationSubmission.id)"
    $pendingStatus = $pending.status
    # What Partner Center says went wrong, for a failed submission's log and summary.
    $pendingDetails = (@($pending.statusDetails.errors) + @($pending.statusDetails.certificationReports) |
        Where-Object { $_ } | ConvertTo-Json -Depth 5 -Compress)
    # Which packages an open draft carries, so whoever has to deal with it can tell a draft a run
    # of this workflow left (a package newer than the published one) from hand edits in Partner
    # Center (the published package only).
    if ($pendingStatus -eq 'PendingCommit') {
        $draftPackages = @($pending.applicationPackages) | Where-Object { $_.version -and $_.fileStatus -ne 'PendingDelete' } |
            ForEach-Object { $_.version }
        Write-Summary "The open draft $($app.pendingApplicationSubmission.id) carries package $(if ($draftPackages) { $draftPackages -join ', ' } else { 'none' })."
    }
}

$publishedVersion = ''
if ($app.lastPublishedApplicationSubmission) {
    $published = Get-PartnerCenter 'Reading the published submission' "$api/submissions/$($app.lastPublishedApplicationSubmission.id)"
    $publishedVersion = @($published.applicationPackages) |
        Where-Object { $_.version -and $_.fileStatus -ne 'PendingDelete' } |
        ForEach-Object { ConvertTo-StoreVersion $_.version } |
        Sort-Object -Descending | Select-Object -First 1 | ForEach-Object { $_.ToString() }
}
Write-Summary "Partner Center: published $(if ($publishedVersion) { $publishedVersion } else { 'nothing' }), pending $(if ($pendingStatus) { $pendingStatus } else { 'nothing' })."

# --- 3. Decide -----------------------------------------------------------------------------------

$decision = Get-StoreSubmitDecision -PendingStatus $pendingStatus -PublishedVersion $publishedVersion `
    -CandidateVersion $candidate.Version.ToString() -DiscardDraft:($env:DISCARD_DRAFT -eq 'true')
Write-Summary "Decision: $($decision.Action), because $($decision.Reason)."

# The open draft goes first when a person asked for it, whatever the versions then decide.
if ($decision.Discard) {
    if ($env:DRY_RUN -eq 'true') { Write-Summary 'Dry run: the open draft would be deleted, as discard_draft asks.' }
    # Someone may have committed the draft in Partner Center since it was read: then it is in
    # flight, must not be replaced, and the run stops instead of submitting over it.
    elseif (-not (Remove-OpenDraft 'discard_draft was ticked')) {
        Write-Host '::error::Store submission needs a person: the draft to discard is no longer a draft, so nothing was deleted or submitted'
        exit 1
    }
}

if ($decision.Action -eq 'Skip') { exit 0 }
if ($decision.Action -eq 'Fail') {
    if ($pendingDetails) { Write-Summary "Partner Center's details: $pendingDetails" }
    Write-Host "::error::Store submission needs a person: $($decision.Reason)"
    exit 1
}
if ($env:DRY_RUN -eq 'true') {
    Write-Summary 'Dry run: nothing uploaded.'
    exit 0
}

# --- 4. Submit -----------------------------------------------------------------------------------

$dir = Join-Path $env:RUNNER_TEMP 'store-submit'
Invoke-Checked 'Downloading the Store package' { gh run download $candidate.RunId --repo $repo --name $candidate.Name --dir $dir } | Out-Null
$package = Join-Path $dir $candidate.Name

Invoke-Checked 'Configuring msstore' {
    msstore reconfigure --tenantId $env:STORE_TENANT_ID --sellerId $env:STORE_SELLER_ID `
        --clientId $env:STORE_CLIENT_ID --clientSecret $env:STORE_CLIENT_SECRET
} | Out-Null

# Into a draft, uncommitted, so the draft can be edited before it goes in. msstore publish deletes
# a pending draft before it makes its own; the decision above has made sure there is none.
# --priceId states the base price, which msstore cannot carry over by itself (see STORE_PRICE_ID).
# It sets one base tier for every market; Deskbar has one market group and no per-market prices,
# so that is the price it already has. A per-market price added in Partner Center later would be
# overwritten by this, so such a change has to come with a different way of pricing here.
if (-not $env:STORE_PRICE_ID) { throw 'STORE_PRICE_ID is not set; the submission would stop on the price anyway.' }
# From the upload on, a failure must not leave the draft behind. The decision above made sure no
# draft was open (or deleted the one asked about), and the concurrency group keeps other runs out,
# so a draft open when this fails is the one this run made. It is deleted and the error rethrown:
# the run still fails and says why, and the next release starts clean. The upload itself is not
# retried; a 75 MB upload that failed is better left to the next release than repeated here.
try {
    Invoke-Checked 'Uploading the package into a draft' {
        msstore publish $package --appId $AppId --noCommit --priceId $env:STORE_PRICE_ID
    } | Write-Host

    $draft = (Invoke-StoreRetry 'Reading the draft' { Invoke-Checked 'Reading the draft' { msstore submission get $AppId } }) -join "`n" | ConvertFrom-Json
    $draft = Set-StoreSubmissionForUpdate $draft $candidate.Version.ToString()
    $json = $draft | ConvertTo-Json -Depth 100 -Compress
    # Its output is NOT echoed: msstore prints the whole submission back, and that includes
    # FileUploadUrl, a writable link to the uploaded package that lasts about a day, which the
    # public run log would show to anyone (it did once, on 2026-11-03; that log was deleted).
    # Invoke-Checked still puts the output into the error when the update fails, and a retry
    # prints only the error's first line.
    Invoke-StoreRetry 'Saving the edited draft' { Invoke-Checked 'Saving the edited draft' { msstore submission update $AppId $json } } | Out-Null

    if ($env:NO_COMMIT -eq 'true') {
        Write-Summary "Draft saved with $($candidate.Name) and NOT submitted. Check it in Partner Center (https://partner.microsoft.com/en-us/dashboard/products/$AppId/overview), then submit or delete it there."
        exit 0
    }
    # A commit that went through although msstore reported a failure leaves the submission
    # CommitStarted or further, not PendingCommit, so the cleanup below never deletes it, and a
    # retry looks first: once the submission is past being a draft, the earlier try went through
    # and committing again would only fail on it.
    $commits = @{ Count = 0 }
    Invoke-StoreRetry 'Committing the submission' {
        $commits.Count++
        if ($commits.Count -gt 1 -and (Get-PendingStatus) -ne 'PendingCommit') { return 'The earlier try went through after all.' }
        Invoke-Checked 'Committing the submission' { msstore submission publish $AppId }
    } | Write-Host
}
catch {
    $failure = $_
    Write-Summary "Submitting $($candidate.Name) failed: $($failure.Exception.Message.Split("`n")[0])"
    try { Remove-OpenDraft 'the run that made it failed, so the next one can try again' | Out-Null }
    catch { Write-Summary "Deleting the draft failed too, so it is still open in Partner Center: $($_.Exception.Message.Split("`n")[0])" }
    throw $failure
}
Write-Summary "Submitted $($candidate.Name) for certification. It goes live by itself once it passes; the daily run reports a failure."
