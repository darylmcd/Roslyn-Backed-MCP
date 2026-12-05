#requires -Version 7.0
<#
.SYNOPSIS
    Proves, from Git and GitHub Actions evidence, that a release commit may be packed without
    re-running the test suite.

.DESCRIPTION
    Operator decision D8-B (conditions C1-C5) replaced the publish job's duplicate unsharded
    suite with evidence that already exists for the exact code being released:

      C1  An unsharded, no-coverage verify-release run (Network tests included) is green on the
          bump's exact base commit. The run comes from .github/workflows/verify-release-base.yml
          on protected main, started by its schedule or an explicit dispatch.
      C2  The release diff (base..release) is only the seven version files and the deletion of
          consumed changelog.d fragments. Version files may change only their version fields;
          CHANGELOG.md may only gain lines. A rename or copy is refused whatever its paths.
      C4  The release pull request's required `validate` check ran the full code route on the
          exact reviewed head, and the landed squash commit has that head's tree.

    -Check selects what is proven:

      BaseRun      C1 for -BaseSha.
      ReleaseDiff  C2 for -BaseSha..-ReleaseSha (Git only, no network).
      Publication  Everything publish-nuget.yml needs for -ReleaseSha (the checked-out commit):
                   it is on origin/main; it is the squash merge of one same-repository release
                   pull request whose reviewed head has the same tree; that head has a trusted
                   green full-route validate run; its single parent is the release base; and
                   BaseRun and ReleaseDiff both hold for that base. With -ReleaseTag, the tag
                   must peel to -ReleaseSha. -EvidencePath receives the proof record that
                   eng/verify-release.ps1 -ReleaseEvidencePath consumes.

    Every failure throws; nothing is downgraded to a warning. GitHub reads go through `gh api`
    and need GH_TOKEN (or a gh login) with actions:read, contents:read and pull-requests:read.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('BaseRun', 'ReleaseDiff', 'Publication')]
    [string]$Check,

    [string]$Repository = $env:GITHUB_REPOSITORY,

    [string]$BaseSha,

    [string]$ReleaseSha,

    [string]$ReleaseTag = '',

    [string]$EvidencePath,

    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:BaseWorkflowPath = '.github/workflows/verify-release-base.yml'
$script:BaseJobName = 'verify-release-base'
$script:BaseStepName = 'Verify release build (unsharded, no coverage, network)'
$script:PullRequestWorkflowPath = '.github/workflows/ci.yml'
# validate is the required aggregate; quality and the SDK floor run only on the full code
# route (eng/resolve-ci-topology.ps1), so their success proves the release PR was not routed
# to the docs or evidence tier.
$script:PullRequestRequiredJobs = @('validate', 'quality', 'sdk-floor (11.0.100)')
$script:VersionFiles = @(
    'Directory.Build.props',
    '.claude-plugin/plugin.json',
    '.claude-plugin/marketplace.json',
    'manifest.json',
    '.claude-plugin/mcp.json',
    '.claude-plugin/server.json'
)
$script:ChangelogPath = 'CHANGELOG.md'
$script:EvidenceSchema = 'roslyn-mcp-release-evidence/1'

function Invoke-Git {
    param([Parameter(Mandatory)][string[]]$Arguments)

    $output = @(& git -C $RepoRoot @Arguments 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "git $($Arguments -join ' ') failed with exit code ${LASTEXITCODE}: $($output -join ' ')"
    }
    return $output
}

function Get-GitLine {
    param([Parameter(Mandatory)][string[]]$Arguments)
    return [string](@(Invoke-Git $Arguments) | Select-Object -Last 1)
}

function Resolve-Commit {
    param([string]$Revision, [Parameter(Mandatory)][string]$Description)

    if ([string]$Revision -cnotmatch '\A[0-9a-f]{40}\z') {
        throw "$Description must be a full 40-character lowercase commit SHA; got '$Revision'."
    }
    & git -C $RepoRoot cat-file -e "$Revision^{commit}" 2>$null
    if ($LASTEXITCODE -ne 0) {
        throw "$Description $Revision is not a commit in this repository."
    }
    return $Revision
}

function Test-IsAncestor {
    param([Parameter(Mandatory)][string]$Ancestor, [Parameter(Mandatory)][string]$Descendant)

    & git -C $RepoRoot merge-base --is-ancestor $Ancestor $Descendant 2>$null
    switch ($LASTEXITCODE) {
        0 { return $true }
        1 { return $false }
        default { throw "git merge-base --is-ancestor $Ancestor $Descendant failed with exit code $LASTEXITCODE." }
    }
}

function Get-FileAtCommit {
    param([Parameter(Mandatory)][string]$Commit, [Parameter(Mandatory)][string]$Path)

    $object = "${Commit}:$Path"
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new('git')
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    foreach ($argument in @('-C', $RepoRoot, 'show', $object)) {
        $startInfo.ArgumentList.Add($argument)
    }

    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        $buffer = [System.IO.MemoryStream]::new()
        try {
            # Drain raw stdout through EOF without rebuilding lines or consuming a BOM.
            $process.StandardOutput.BaseStream.CopyTo($buffer)
            $process.WaitForExit()
            if ($process.ExitCode -ne 0) {
                throw "git show $object failed with exit code $($process.ExitCode)."
            }
            $utf8 = [System.Text.UTF8Encoding]::new($false, $true)
            return $utf8.GetString($buffer.ToArray())
        }
        catch [System.Text.DecoderFallbackException] {
            throw "Git blob $object is not valid UTF-8."
        }
        finally {
            $buffer.Dispose()
        }
    }
    finally {
        $process.Dispose()
    }
}

function Get-CanonicalVersion {
    param([Parameter(Mandatory)][string]$Commit)

    $props = Get-FileAtCommit -Commit $Commit -Path 'Directory.Build.props'
    $match = [regex]::Match($props, '<Version>([^<]+)</Version>')
    if (-not $match.Success -or $match.Groups[1].Value -cnotmatch '\A\d+\.\d+\.\d+\z') {
        throw "Directory.Build.props at $Commit has no MAJOR.MINOR.PATCH <Version>."
    }
    return $match.Groups[1].Value
}

function Assert-Repository {
    if ([string]::IsNullOrWhiteSpace($Repository) -or $Repository -cnotmatch '\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z') {
        throw "Repository must be owner/name (pass -Repository or set GITHUB_REPOSITORY); got '$Repository'."
    }
}

function Invoke-GitHubApi {
    param([Parameter(Mandatory)][string]$Endpoint)

    $output = @(& gh api $Endpoint 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "gh api $Endpoint failed with exit code ${LASTEXITCODE}: $($output -join ' ')"
    }
    try {
        return (($output -join "`n") | ConvertFrom-Json -Depth 32 -NoEnumerate -ErrorAction Stop)
    }
    catch {
        throw "gh api $Endpoint returned unreadable JSON."
    }
}

function Get-PropertyValue {
    param($Object, [Parameter(Mandatory)][string]$Name)

    if ($null -eq $Object -or $Object -isnot [pscustomobject]) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Get-RunJobs {
    param([Parameter(Mandatory)]$Run)

    $runId = Get-PropertyValue $Run 'id'
    $attempt = Get-PropertyValue $Run 'run_attempt'
    $response = Invoke-GitHubApi "repos/$Repository/actions/runs/$runId/attempts/$attempt/jobs?per_page=100"
    return @(Get-PropertyValue $response 'jobs')
}

function Test-TrustedRun {
    param(
        [Parameter(Mandatory)]$Run,
        [Parameter(Mandatory)][string]$WorkflowPath,
        [Parameter(Mandatory)][string]$HeadSha,
        [Parameter(Mandatory)][string[]]$Events
    )

    return (
        (Get-PropertyValue $Run 'path') -ceq $WorkflowPath -and
        (Get-PropertyValue $Run 'head_sha') -ceq $HeadSha -and
        (Get-PropertyValue $Run 'event') -cin $Events -and
        (Get-PropertyValue $Run 'status') -ceq 'completed' -and
        (Get-PropertyValue $Run 'conclusion') -ceq 'success' -and
        (Get-PropertyValue (Get-PropertyValue $Run 'repository') 'full_name') -ceq $Repository -and
        (Get-PropertyValue (Get-PropertyValue $Run 'head_repository') 'full_name') -ceq $Repository)
}

# C1. The base workflow skips its suite when a SHA is already proven, and a run whose suite job
# was skipped still concludes success, so the proof is the suite job and its verify step having
# run and passed, never the run conclusion alone.
function Get-BaseRunProof {
    param([Parameter(Mandatory)][string]$Sha)

    Assert-Repository
    $response = Invoke-GitHubApi "repos/$Repository/actions/workflows/verify-release-base.yml/runs?head_sha=$Sha&per_page=100"
    $candidates = @(@(Get-PropertyValue $response 'workflow_runs') | Where-Object {
        (Test-TrustedRun -Run $_ -WorkflowPath $script:BaseWorkflowPath -HeadSha $Sha -Events @('schedule', 'workflow_dispatch')) -and
        (Get-PropertyValue $_ 'head_branch') -ceq 'main'
    })
    foreach ($run in $candidates) {
        $job = @(Get-RunJobs -Run $run | Where-Object { (Get-PropertyValue $_ 'name') -ceq $script:BaseJobName }) |
            Select-Object -First 1
        if ($null -eq $job -or (Get-PropertyValue $job 'conclusion') -cne 'success') { continue }
        $step = @(@(Get-PropertyValue $job 'steps') | Where-Object { (Get-PropertyValue $_ 'name') -ceq $script:BaseStepName }) |
            Select-Object -First 1
        if ($null -eq $step -or (Get-PropertyValue $step 'conclusion') -cne 'success') { continue }
        return [pscustomobject]@{
            RunId = Get-PropertyValue $run 'id'
            RunAttempt = Get-PropertyValue $run 'run_attempt'
            Event = Get-PropertyValue $run 'event'
        }
    }
    throw ("No trusted green $script:BaseJobName run proves base $Sha. Dispatch it on main " +
        "(gh workflow run verify-release-base.yml --ref main) while main is at $Sha, or wait for the schedule.")
}

# C2.
function Assert-ReleaseOnlyDiff {
    param([Parameter(Mandatory)][string]$Base, [Parameter(Mandatory)][string]$Release)

    if (-not (Test-IsAncestor -Ancestor $Base -Descendant $Release)) {
        throw "Release $Release does not descend from base $Base."
    }

    $baseVersion = Get-CanonicalVersion -Commit $Base
    $releaseVersion = Get-CanonicalVersion -Commit $Release
    if ([version]$releaseVersion -le [version]$baseVersion) {
        throw "Release version $releaseVersion does not advance base version $baseVersion."
    }

    # -z keeps paths literal; --find-renames/--find-copies make a moved or copied file visible
    # as R/C instead of a deletion the fragment rule would otherwise accept.
    $raw = (@(Invoke-Git @('diff', '--name-status', '-z', '--no-ext-diff', '--find-renames', '--find-copies', $Base, $Release)) -join "`n")
    $fields = @($raw -split "`0" | ForEach-Object { $_.Trim("`n") } | Where-Object { $_ -ne '' })
    $modified = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    $violations = [System.Collections.Generic.List[string]]::new()
    $deletedFragments = [System.Collections.Generic.List[string]]::new()
    for ($i = 0; $i -lt $fields.Count; ) {
        $status = $fields[$i]
        if ($status -cmatch '\A[RC]') {
            if ($i + 2 -ge $fields.Count) { throw 'git diff --name-status returned a truncated rename record.' }
            $violations.Add("$status $($fields[$i + 1]) -> $($fields[$i + 2]) (renames and copies are not release edits)")
            $i += 3
            continue
        }
        if ($i + 1 -ge $fields.Count) { throw 'git diff --name-status returned a truncated record.' }
        $path = $fields[$i + 1]
        $i += 2
        if ($status -ceq 'M' -and ($path -cin $script:VersionFiles -or $path -ceq $script:ChangelogPath)) {
            [void]$modified.Add($path)
        }
        elseif ($status -ceq 'D' -and $path -cmatch '\Achangelog\.d/[^/]+\.md\z' -and $path -cne 'changelog.d/README.md') {
            $deletedFragments.Add($path)
        }
        else {
            $violations.Add("$status $path")
        }
    }
    foreach ($required in @($script:VersionFiles + $script:ChangelogPath)) {
        if (-not $modified.Contains($required)) { $violations.Add("missing version edit: $required") }
    }
    if ($violations.Count -gt 0) {
        throw "Release diff $Base..$Release is not a release-only bump: $($violations -join '; ')."
    }

    # Each version file may differ only in its version fields: the base text with those fields
    # rewritten to the release version must equal the release text exactly.
    $escaped = [regex]::Escape($baseVersion)
    $versionField = "(?<=<Version>|""version"":\s*""|Darylmcd\.RoslynMcp@)$escaped(?=</Version>|"")"
    foreach ($path in $script:VersionFiles) {
        $expected = [regex]::Replace((Get-FileAtCommit -Commit $Base -Path $path), $versionField, $releaseVersion)
        $actual = Get-FileAtCommit -Commit $Release -Path $path
        if (-not [string]::Equals($expected, $actual, [System.StringComparison]::Ordinal)) {
            throw "Release diff edits $path beyond its version fields ($baseVersion -> $releaseVersion)."
        }
    }

    $counts = (Get-GitLine @('diff', '--numstat', '--no-ext-diff', $Base, $Release, '--', $script:ChangelogPath)) -split "`t"
    if ($counts.Count -lt 3 -or $counts[1] -cne '0') {
        throw 'Release diff removes or rewrites existing CHANGELOG.md lines; a release may only add its section.'
    }
    $header = "## [$releaseVersion] - "
    $baseChangelog = Get-FileAtCommit -Commit $Base -Path $script:ChangelogPath
    $releaseChangelog = Get-FileAtCommit -Commit $Release -Path $script:ChangelogPath
    if ($baseChangelog.Contains($header, [System.StringComparison]::Ordinal) -or
        -not $releaseChangelog.Contains("`n$header", [System.StringComparison]::Ordinal)) {
        throw "Release diff does not add a new CHANGELOG.md section headed '$header'."
    }

    return [pscustomobject]@{
        BaseVersion = $baseVersion
        ReleaseVersion = $releaseVersion
        DeletedFragments = $deletedFragments.ToArray()
    }
}

# C4: the reviewed head's trusted, full-route required check.
function Get-PullRequestValidateProof {
    param(
        [Parameter(Mandatory)][string]$HeadSha,
        [Parameter(Mandatory)][string]$HeadBranch,
        [Parameter(Mandatory)][int]$PullRequestNumber
    )

    # GitHub empties a run's pull_requests list once the pull request merges and its branch is
    # deleted, so the run is bound to the pull request through its exact head SHA and branch.
    $response = Invoke-GitHubApi "repos/$Repository/actions/runs?head_sha=$HeadSha&event=pull_request&per_page=100"
    $candidates = @(@(Get-PropertyValue $response 'workflow_runs') | Where-Object {
        (Test-TrustedRun -Run $_ -WorkflowPath $script:PullRequestWorkflowPath -HeadSha $HeadSha -Events @('pull_request')) -and
        (Get-PropertyValue $_ 'head_branch') -ceq $HeadBranch
    })
    foreach ($run in $candidates) {
        $jobs = @(Get-RunJobs -Run $run)
        $missing = @($script:PullRequestRequiredJobs | Where-Object {
            $name = $_
            @($jobs | Where-Object { (Get-PropertyValue $_ 'name') -ceq $name -and (Get-PropertyValue $_ 'conclusion') -ceq 'success' }).Count -ne 1
        })
        $legs = @($jobs | Where-Object { ([string](Get-PropertyValue $_ 'name')).StartsWith('validate-leg (', [System.StringComparison]::Ordinal) })
        $failedLegs = @($legs | Where-Object { (Get-PropertyValue $_ 'conclusion') -cne 'success' })
        if ($missing.Count -eq 0 -and $legs.Count -gt 0 -and $failedLegs.Count -eq 0) {
            return [pscustomobject]@{
                RunId = Get-PropertyValue $run 'id'
                RunAttempt = Get-PropertyValue $run 'run_attempt'
                LegCount = $legs.Count
            }
        }
    }
    throw "No trusted green full-route ci.yml validate run exists for pull request #$PullRequestNumber head $HeadSha."
}

function Get-PublicationProof {
    param([Parameter(Mandatory)][string]$Release)

    Assert-Repository
    $main = Get-GitLine @('rev-parse', '--verify', 'refs/remotes/origin/main^{commit}')
    if (-not (Test-IsAncestor -Ancestor $Release -Descendant $main)) {
        throw "Release commit $Release is not on origin/main ($main)."
    }
    if (-not [string]::IsNullOrWhiteSpace($ReleaseTag)) {
        if ($ReleaseTag -cnotmatch '\Av\d+\.\d+\.\d+\z') { throw "Release tag '$ReleaseTag' is not vMAJOR.MINOR.PATCH." }
        $tagged = Get-GitLine @('rev-parse', '--verify', "refs/tags/$ReleaseTag^{commit}")
        if ($tagged -cne $Release) { throw "Tag $ReleaseTag peels to $tagged, not the release commit $Release." }
    }

    $parents = @((Get-GitLine @('rev-list', '--parents', '-n', '1', $Release)) -split ' ' | Select-Object -Skip 1)
    if ($parents.Count -ne 1) {
        throw "Release commit $Release has $($parents.Count) parents; a release lands as one squash commit."
    }
    $base = $parents[0]

    $diff = Assert-ReleaseOnlyDiff -Base $base -Release $Release
    if (-not [string]::IsNullOrWhiteSpace($ReleaseTag) -and $ReleaseTag -cne "v$($diff.ReleaseVersion)") {
        throw "Tag $ReleaseTag does not name release version $($diff.ReleaseVersion)."
    }

    $pulls = @(Invoke-GitHubApi "repos/$Repository/commits/$Release/pulls?per_page=100" | ForEach-Object { $_ })
    $landed = @($pulls | Where-Object {
        -not [string]::IsNullOrWhiteSpace([string](Get-PropertyValue $_ 'merged_at')) -and
        (Get-PropertyValue $_ 'merge_commit_sha') -ceq $Release -and
        (Get-PropertyValue (Get-PropertyValue $_ 'base') 'ref') -ceq 'main' -and
        (Get-PropertyValue (Get-PropertyValue (Get-PropertyValue $_ 'base') 'repo') 'full_name') -ceq $Repository -and
        (Get-PropertyValue (Get-PropertyValue (Get-PropertyValue $_ 'head') 'repo') 'full_name') -ceq $Repository
    })
    if ($landed.Count -ne 1) {
        throw "Release commit $Release is not the squash merge of exactly one same-repository pull request into main (found $($landed.Count))."
    }
    $pull = $landed[0]
    $number = [int](Get-PropertyValue $pull 'number')
    $headSha = [string](Get-PropertyValue (Get-PropertyValue $pull 'head') 'sha')
    $headBranch = [string](Get-PropertyValue (Get-PropertyValue $pull 'head') 'ref')
    if ($headSha -cnotmatch '\A[0-9a-f]{40}\z' -or [string]::IsNullOrWhiteSpace($headBranch)) {
        throw "Pull request #$number reports no head SHA or branch."
    }
    $title = [string](Get-PropertyValue $pull 'title')
    if ($title -cne "release: v$($diff.ReleaseVersion)") {
        throw "Pull request #$number title '$title' is not 'release: v$($diff.ReleaseVersion)'."
    }

    Invoke-Git @('fetch', '--quiet', '--no-tags', 'origin', "+refs/pull/$number/head:refs/release-evidence/pull-head") | Out-Null
    $fetchedHead = Get-GitLine @('rev-parse', '--verify', 'refs/release-evidence/pull-head^{commit}')
    if ($fetchedHead -cne $headSha) {
        throw "Pull request #$number head moved: GitHub reports $headSha, refs/pull/$number/head is $fetchedHead."
    }
    $releaseTree = Get-GitLine @('rev-parse', "$Release^{tree}")
    $headTree = Get-GitLine @('rev-parse', "$headSha^{tree}")
    if ($releaseTree -cne $headTree) {
        throw "Release commit tree $releaseTree differs from reviewed pull request #$number head $headSha tree $headTree."
    }

    $validate = Get-PullRequestValidateProof -HeadSha $headSha -HeadBranch $headBranch -PullRequestNumber $number
    $baseRun = Get-BaseRunProof -Sha $base

    return [ordered]@{
        schema = $script:EvidenceSchema
        repository = $Repository
        releaseSha = $Release
        releaseTree = $releaseTree
        releaseVersion = $diff.ReleaseVersion
        baseSha = $base
        baseVersion = $diff.BaseVersion
        consumedFragments = $diff.DeletedFragments
        pullRequest = $number
        pullRequestHeadSha = $headSha
        validateRunId = $validate.RunId
        validateRunAttempt = $validate.RunAttempt
        validateLegCount = $validate.LegCount
        baseRunId = $baseRun.RunId
        baseRunAttempt = $baseRun.RunAttempt
        baseRunEvent = $baseRun.Event
    }
}

switch ($Check) {
    'BaseRun' {
        $sha = Resolve-Commit -Revision $BaseSha -Description 'BaseSha'
        $proof = Get-BaseRunProof -Sha $sha
        Write-Host "Base $sha is proven by $script:BaseJobName run $($proof.RunId) attempt $($proof.RunAttempt) ($($proof.Event))."
    }
    'ReleaseDiff' {
        $base = Resolve-Commit -Revision $BaseSha -Description 'BaseSha'
        $release = Resolve-Commit -Revision $ReleaseSha -Description 'ReleaseSha'
        $diff = Assert-ReleaseOnlyDiff -Base $base -Release $release
        Write-Host "Release diff $base..$release is release-only: $($diff.BaseVersion) -> $($diff.ReleaseVersion), $($diff.DeletedFragments.Count) consumed fragment(s)."
    }
    'Publication' {
        $release = Resolve-Commit -Revision $ReleaseSha -Description 'ReleaseSha'
        $proof = Get-PublicationProof -Release $release
        if (-not [string]::IsNullOrWhiteSpace($EvidencePath)) {
            $proof | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $EvidencePath -Encoding utf8
        }
        Write-Host ("Release $release (v$($proof.releaseVersion), PR #$($proof.pullRequest)) is proven: " +
            "validate run $($proof.validateRunId)/$($proof.validateRunAttempt) on head $($proof.pullRequestHeadSha), " +
            "base $($proof.baseSha) run $($proof.baseRunId)/$($proof.baseRunAttempt).")
    }
}
