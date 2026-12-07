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
$assets = @($zip, $setup)
$fields = 'tagName,isDraft,isPrerelease,url,assets'
$notes = Join-Path $repoRoot 'docs/RELEASE_NOTES.md'

$existing = gh release view $Tag --repo $repo --json $fields 2>$null
if ($LASTEXITCODE -eq 0) {
    $release = $existing | ConvertFrom-Json
    if (!$release.isDraft) {
        foreach ($file in $assets) {
            if (!($release.assets | Where-Object { $_.name -eq $file.Name -and $_.state -eq 'uploaded' })) {
                throw "Published release does not contain $($file.Name). A published release is never overwritten automatically."
            }
        }
        Write-Host "Release already published: $($release.url)"
        return
    }
    gh release upload $Tag $zip.FullName $setup.FullName --repo $repo --clobber
} else {
    $options = @('--repo', $repo, '--verify-tag', '--draft', '--title', "CampusLink $version", '--notes-file', $notes)
    if (([version]$version).Major -eq 0) { $options += '--prerelease' }
    gh release create $Tag $zip.FullName $setup.FullName @options
}
if ($LASTEXITCODE -ne 0) { throw 'GitHub could not attach both packages. The release was not published.' }

$draft = gh release view $Tag --repo $repo --json $fields | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$draft.isDraft -or $draft.tagName -ne $Tag) { throw 'Draft release verification failed.' }
foreach ($file in $assets) {
    if (!($draft.assets | Where-Object { $_.name -eq $file.Name -and $_.size -eq $file.Length -and $_.state -eq 'uploaded' })) {
        throw "Attachment verification failed for $($file.Name); keeping draft unpublished."
    }
}
gh release edit $Tag --repo $repo --draft=false
if ($LASTEXITCODE -ne 0) { throw 'GitHub could not publish the release.' }
