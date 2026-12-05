param([string]$PublishedRef)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$chrome = Join-Path $repo 'chrome'
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = Join-Path $tempRoot ('rr-chrome-stage-' + [Guid]::NewGuid().ToString('N'))
$source = Join-Path $fixture 'source'
$originalLocal = $env:LOCALAPPDATA

function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Write-Manifest([string]$Version) {
    $manifest.version = $Version
    [IO.File]::WriteAllText((Join-Path $source 'manifest.json'), ($manifest | ConvertTo-Json -Depth 6))
}

function Export-ChromePackage([string]$Revision, [string]$Folder) {
    $archive = "$Folder.zip"
    git -C $repo archive --format=zip -o $archive $Revision chrome
    if ($LASTEXITCODE -ne 0) { throw "Cannot export the Chrome package at $Revision." }
    Expand-Archive -LiteralPath $archive -DestinationPath $Folder
    Join-Path $Folder 'chrome'
}

try {
    [IO.Directory]::CreateDirectory($source) | Out-Null
    $env:LOCALAPPDATA = Join-Path $fixture 'local'
    $installer = Join-Path $source 'Install-ChromeReader.ps1'
    Copy-Item -LiteralPath (Join-Path $chrome 'Install-ChromeReader.ps1') -Destination $installer
    $manifest = @{
        manifest_version = 3
        name = 'Reply Reader'
        key = (Get-Content -Raw -LiteralPath (Join-Path $chrome 'manifest.json') | ConvertFrom-Json).key
        background = @{ service_worker = 'worker.js' }
        content_scripts = @(@{ matches = @('https://*/*'); js = @('content.js') })
    }
    Write-Manifest '1.0.0'
    [IO.File]::WriteAllText((Join-Path $source 'worker.js'), '// worker A')
    [IO.File]::WriteAllText((Join-Path $source 'content.js'), '// content A')
    $receipt = & $installer -StageOnly
    $worker = Join-Path $receipt.ExtensionFolder 'worker.js'
    $content = Join-Path $receipt.ExtensionFolder 'content.js'
    $stagedManifest = Join-Path $receipt.ExtensionFolder 'manifest.json'
    Assert ($receipt.ExtensionId -ceq 'ajkdkageimbgbfbcfpjpajlebbejdcek') 'Incorrect extension ID.'
    Assert ([IO.File]::ReadAllText($worker) -ceq '// worker A') 'Initial stage missed the worker.'

    $stamp = ([datetime]'2020-01-02T00:00:00Z').ToUniversalTime()
    [IO.File]::SetLastWriteTimeUtc($worker, $stamp)
    [IO.File]::SetLastWriteTimeUtc($stagedManifest, $stamp)
    $null = & $installer -StageOnly
    Assert ([IO.File]::GetLastWriteTimeUtc($worker) -eq $stamp) 'An identical install rewrote a runtime asset.'
    Assert ([IO.File]::GetLastWriteTimeUtc($stagedManifest) -eq $stamp) 'An identical install republished the manifest.'

    [IO.File]::WriteAllText((Join-Path $source 'worker.js'), '// worker B')
    [IO.File]::WriteAllText((Join-Path $source 'content.js'), '// content B')
    $versionError = $null
    try { $null = & $installer -StageOnly } catch { $versionError = $_.Exception.Message }
    Assert ($versionError -like '*needs a new manifest version*') 'Same-version byte changes were not rejected.'
    Assert ([IO.File]::ReadAllText($worker) -ceq '// worker A') 'Rejected release changed the worker.'

    Write-Manifest '1.1.0'
    # Allow the installer to read this asset, then force its atomic replacement to fail.
    $held = [IO.File]::Open($content, 'Open', 'Read', 'Read')
    $stageError = $null
    try { $null = & $installer -StageOnly } catch { $stageError = $_.Exception } finally { $held.Dispose() }
    Assert ($null -ne $stageError) 'A write-locked asset did not stop publication.'
    Assert ([IO.File]::ReadAllText($worker) -ceq '// worker A') 'The earlier worker write was not rolled back.'
    Assert ((Get-Content -Raw -LiteralPath $stagedManifest | ConvertFrom-Json).version -ceq '1.0.0') 'Interrupted staging published the new version.'

    $null = & $installer -StageOnly
    Assert ((Get-Content -Raw -LiteralPath $stagedManifest | ConvertFrom-Json).version -ceq '1.1.0') 'Retry did not publish the new version.'
    Assert ([IO.File]::ReadAllText($worker) -ceq '// worker B') 'Retry missed the worker update.'
    Assert ([IO.File]::ReadAllText($content) -ceq '// content B') 'Retry missed the content update.'
    Write-Manifest '1.0.9'
    $downgradeError = $null
    try { $null = & $installer -StageOnly } catch { $downgradeError = $_.Exception.Message }
    Assert ($downgradeError -like '*over newer version*') 'A normal install accepted a downgrade.'
    Assert ((Get-Content -Raw -LiteralPath $stagedManifest | ConvertFrom-Json).version -ceq '1.1.0') 'Downgrade changed the installed version.'
    Assert (@(Get-ChildItem -LiteralPath $receipt.ExtensionFolder -Filter '*.tmp').Count -eq 0) 'Temporary files remain.'
    'PASS Chrome staging, identical reinstall, immutable versions, rollback, retry and downgrade protection'

    if ($PublishedRef) {
        $base = git -C $repo merge-base HEAD $PublishedRef
        if ($LASTEXITCODE -ne 0 -or $base -notmatch '^[a-f0-9]{40}$') { throw "Cannot determine published baseline from $PublishedRef." }
        # Export both commits identically so Windows checkout line endings cannot look like a release.
        $published = Export-ChromePackage $base (Join-Path $fixture 'published')
        $release = Export-ChromePackage 'HEAD' (Join-Path $fixture 'candidate')

        $env:LOCALAPPDATA = Join-Path $fixture 'release-test'
        $baseline = & (Join-Path $published 'Install-ChromeReader.ps1') -StageOnly
        $manifestPath = Join-Path $baseline.ExtensionFolder 'manifest.json'
        $before = (Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json).version
        $candidate = & (Join-Path $release 'Install-ChromeReader.ps1') -StageOnly
        $after = (Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json).version
        $expected = (Get-Content -Raw -LiteralPath (Join-Path $release 'manifest.json') | ConvertFrom-Json).version
        Assert ($candidate.ExtensionFolder -eq $baseline.ExtensionFolder -and $after -ceq $expected) 'Candidate did not publish to the existing install.'
        "PASS published Chrome package $before ($base) staged to candidate $after"
    }
} finally {
    $env:LOCALAPPDATA = $originalLocal
    $verified = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($verified).TrimEnd('\') -ine $tempRoot.TrimEnd('\') -or
        [IO.Path]::GetFileName($verified) -notmatch '^rr-chrome-stage-[0-9a-f]{32}$') {
        throw "Unexpected fixture path: $verified"
    }
    if (Test-Path -LiteralPath $verified) { Remove-Item -LiteralPath $verified -Recurse -Force }
}
