[CmdletBinding()]
param([Parameter(Mandatory)][string]$Tag)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($Tag -notmatch '^v\d+\.\d+\.\d+$' -or $Tag -ne "v$version") { throw 'The release tag must match Directory.Build.props.' }
$repo = 'IcebearHound/CampusLink'
$out = Join-Path $repoRoot 'artifacts'
$zip = Get-Item -LiteralPath (Join-Path $out "CampusLink-$version-win-x64.zip")
$setup = Get-Item -LiteralPath (Join-Path $out "CampusLink-$version-win-x64-Setup.exe")
# Keep versioned URLs for existing clients. GitHub latest/download needs fixed asset names.
$aliases = foreach ($file in @($zip, $setup)) {
    $alias = Join-Path $out ($file.Name.Replace("-$version-win-x64", '-win-x64'))
    Copy-Item -LiteralPath $file.FullName -Destination $alias -Force
    Get-Item -LiteralPath $alias
}
$assets = @($zip, $setup) + @($aliases)
$paths = @($assets.FullName)
$fields = 'tagName,isDraft,isPrerelease,url,assets'
# The updater displays the release body. Leave the archive in the repository,
# not in every single update prompt.
$history = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $repoRoot 'docs/RELEASE_NOTES.md')
$summary = ($history -split '(?m)\r?\n(?=# CampusLink )', 2)[0].Trim()
if (!$summary.StartsWith("# CampusLink $version ") -or $summary -notmatch '(?m)^- \S') {
    throw "Expected a non-empty CampusLink $version entry at the start of docs/RELEASE_NOTES.md."
}
$notes = Join-Path $out "CampusLink-$version-notes.md"
[IO.File]::WriteAllText($notes, $summary + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))

# A delayed older tag must not replace the latest stable release.
$releases = gh release list --repo $repo --limit 100 --json tagName,isLatest
if ($LASTEXITCODE -ne 0) { throw 'Could not determine the current latest release.' }
$latest = $releases | ConvertFrom-Json | Where-Object isLatest
$latestVersion = if ($latest) { [version]($latest.tagName.TrimStart('v')) }
$makeLatest = ([version]$version).Major -gt 0 -and (!$latestVersion -or [version]$version -ge $latestVersion)

function Set-PagesOutput([bool]$Deploy) {
    if ($env:GITHUB_OUTPUT) { Add-Content -LiteralPath $env:GITHUB_OUTPUT "deploy_pages=$($Deploy.ToString().ToLowerInvariant())" }
}

$existing = gh release view $Tag --repo $repo --json $fields 2>$null
if ($LASTEXITCODE -eq 0) {
    $release = $existing | ConvertFrom-Json
    if (!$release.isDraft) {
        foreach ($file in $assets) {
            if (!($release.assets | Where-Object { $_.name -eq $file.Name -and $_.state -eq 'uploaded' })) {
                throw "Published release does not contain $($file.Name). A published release is never overwritten automatically."
            }
        }
        Set-PagesOutput ($latest.tagName -eq $Tag -and !$release.isPrerelease)
        Write-Host "Release already published: $($release.url)"
        return
    }
    gh release upload $Tag @paths --repo $repo --clobber
} else {
    $options = @('--repo', $repo, '--verify-tag', '--draft', '--title', "CampusLink $version", '--notes-file', $notes)
    if (([version]$version).Major -eq 0) { $options += '--prerelease' }
    gh release create $Tag @paths @options
}
if ($LASTEXITCODE -ne 0) { throw 'GitHub could not attach both packages. The release was not published.' }

$draft = gh release view $Tag --repo $repo --json $fields | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$draft.isDraft -or $draft.tagName -ne $Tag) { throw 'Draft release verification failed.' }
foreach ($file in $assets) {
    if (!($draft.assets | Where-Object { $_.name -eq $file.Name -and $_.size -eq $file.Length -and $_.state -eq 'uploaded' })) {
        throw "Attachment verification failed for $($file.Name); keeping draft unpublished."
    }
}
gh release edit $Tag --repo $repo --draft=false "--latest=$($makeLatest.ToString().ToLowerInvariant())"
if ($LASTEXITCODE -ne 0) { throw 'GitHub could not publish the release.' }
Set-PagesOutput $makeLatest
