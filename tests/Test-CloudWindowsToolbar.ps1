[CmdletBinding()]
param([switch]$HostedDesktop)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$settings = Join-Path $env:LOCALAPPDATA 'CodexReplyReader'
$registry = 'HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.replyreader.chrome'
if ($HostedDesktop) {
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') {
        throw 'HostedDesktop requires an isolated GitHub-hosted Windows runner.'
    }
    if ((Test-Path -LiteralPath $settings) -or (Test-Path -LiteralPath $registry)) {
        throw 'The native integration test requires a clean installation and registry.'
    }
    & node -e "require('playwright').chromium.executablePath()"
    if ($LASTEXITCODE -ne 0) { throw 'Install Playwright and its chromium browser in the Windows job.' }
}

$nonce = [Guid]::NewGuid().ToString('N')
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("rr-cloud-windows-$nonce")
$reader = Join-Path $scratch 'Codex Reply Reader.exe'
$driver = Join-Path $scratch 'CloudToolbar.exe'
New-Item -ItemType Directory -Path $scratch | Out-Null
try {
    & (Join-Path $repo 'Build.ps1') -OutputPath $reader | Out-Null
    & python -I -B (Join-Path $PSScriptRoot 'Test-HazelTiming.py')
    if ($LASTEXITCODE -ne 0) { throw 'Local voice timing tests failed.' }
    $references = 'WindowsBase', 'UIAutomationClient', 'UIAutomationTypes' | ForEach-Object {
        "/reference:$framework/WPF/$_.dll"
    }
    & (Join-Path $framework 'csc.exe') /nologo /target:exe /warnaserror+ "/out:$driver" @references (Join-Path $PSScriptRoot 'cloud-windows-toolbar.cs')
    if ($LASTEXITCODE -ne 0) { throw 'The Windows toolbar test driver did not compile.' }
    $switchReader = Join-Path $scratch 'CloudDesktopSwitch.exe'
    & (Join-Path $framework 'csc.exe') /nologo /target:winexe /warnaserror+ "/out:$switchReader" "/reference:$reader" `
        /reference:System.Net.Http.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll `
        (Join-Path $PSScriptRoot 'cloud-desktop-switch.cs')
    if ($LASTEXITCODE -ne 0) { throw 'The Windows desktop player switch test did not compile.' }
    $pcmCheck = Start-Process -FilePath $switchReader -ArgumentList '--check-pcm' -WindowStyle Hidden -Wait -PassThru
    if ($pcmCheck.ExitCode -ne 0) { throw 'Offline voice routing, transcript capture or playback failed.' }
    Write-Output 'Queued voice, transcript consent, pause and resume checks passed.'
    & node --check (Join-Path $PSScriptRoot 'cloud-windows-toolbar.cjs')
    if ($LASTEXITCODE -ne 0) { throw 'The Windows browser driver did not parse.' }

    $report = Join-Path $scratch 'page-highlight.txt'
    $checks = Start-Process -FilePath $reader -ArgumentList ('--verify-page-highlight "' + $report + '"') -WindowStyle Hidden -Wait -PassThru
    if ($checks.ExitCode -ne 0 -or !(Test-Path -LiteralPath $report)) { throw 'Page highlight regressions failed.' }
    $lines = @(Get-Content -LiteralPath $report)
    if (!$lines.Count -or @($lines | Where-Object { $_ -notmatch '^PASS:' }).Count) { throw "Unexpected page highlight result: $lines" }
    Write-Output ("Page highlight checks passed: " + $lines.Count)
    $diagnostics = Join-Path $scratch 'diagnostics.txt'
    $checks = Start-Process -FilePath $reader -ArgumentList ('--verify-diagnostics "' + $diagnostics + '"') -WindowStyle Hidden -Wait -PassThru
    Get-Content -LiteralPath $diagnostics
    if ($checks.ExitCode -ne 0) { throw 'Offline narration and reader diagnostics failed.' }
    $trackingDriver = Join-Path $scratch 'HostedTracker.exe'
    & (Join-Path $framework 'csc.exe') /nologo /target:exe /warnaserror+ "/out:$trackingDriver" @references `
        /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Web.Extensions.dll `
        (Join-Path $PSScriptRoot 'cloud-tracker.cs')
    if ($LASTEXITCODE -ne 0) { throw 'The hosted tracker test did not compile.' }
    & node --check (Join-Path $PSScriptRoot 'cloud-tracker.cjs')
    if ($LASTEXITCODE -ne 0) { throw 'The hosted layout fixture did not parse.' }
    if ($HostedDesktop) {
        & node (Join-Path $PSScriptRoot 'cloud-tracker.cjs') $trackingDriver $reader $scratch
        if ($LASTEXITCODE -ne 0) { throw 'The tracked browser fixture failed.' }
    }
    $nativeControls = Join-Path $scratch 'CloudNativeControls.exe'
    & (Join-Path $framework 'csc.exe') /nologo /target:exe /warnaserror+ "/out:$nativeControls" /reference:System.Web.Extensions.dll (Join-Path $PSScriptRoot 'cloud-native-controls.cs')
    if ($LASTEXITCODE -ne 0) { throw 'The native player control fixture did not compile.' }
    & $nativeControls $reader
    if ($LASTEXITCODE -ne 0) { throw 'The native player control round trip failed.' }
    & (Join-Path $PSScriptRoot 'Test-ClaudeLookup.ps1') -ReaderPath $reader
    if ($LASTEXITCODE -ne 0) { throw 'Claude lookup regressions failed.' }

    # Use the normal bundled app-server discovery under this temporary synthetic package path.
    $fixtureFolder = Join-Path $scratch 'WindowsApps/OpenAI.Codex_OfflineFixture'
    $resources = Join-Path $fixtureFolder 'resources'
    New-Item -ItemType Directory -Path $resources -Force | Out-Null
    $fixture = Join-Path $fixtureFolder 'Codex.exe'
    # This fixture uses a subset of the optional fields on the shared UIA test provider.
    & (Join-Path $framework 'csc.exe') /nologo /target:exe /warnaserror+ /nowarn:0649 "/out:$fixture" @references `
        "/reference:$framework/WPF/UIAutomationProvider.dll" /reference:System.Net.Http.dll /reference:System.Web.Extensions.dll `
        (Join-Path $PSScriptRoot 'ClaudeLookupFixture.cs') (Join-Path $PSScriptRoot 'cloud-saved-table.cs')
    if ($LASTEXITCODE -ne 0) { throw 'The Codex saved table test driver did not compile.' }
    Copy-Item -LiteralPath $fixture -Destination (Join-Path $resources 'codex.exe')
    $fixtureMode = if ($HostedDesktop) { 'hosted' } else { 'offline' }
    & $fixture $reader $fixtureMode
    if ($LASTEXITCODE -ne 0) { throw 'Saved Codex narration did not reach the expected speech payload.' }

    if ($HostedDesktop) {
        & (Join-Path $PSScriptRoot 'Test-ScreenshotFollow.ps1') -ReaderPath $reader -HostedDesktop
        $installed = & (Join-Path $repo 'chrome/Install-ChromeReader.ps1') -ReaderPath $reader
        if ((Test-Path -LiteralPath (Join-Path $scratch '.env.local')) -or !(Test-Path -LiteralPath $registry)) {
            throw 'Expected a registered, credential-free test installation.'
        }
        Write-Output ("Installed Windows host and extension " + $installed.ExtensionId)
        # ReaderPanel rate 3 is 1x. A routing test can now reach the missing-key speech
        # boundary on an image without ffmpeg. Browser follow-along has its own 2.5x test.
        [IO.File]::WriteAllText((Join-Path $settings 'pace.txt'), '3')
        & node (Join-Path $PSScriptRoot 'cloud-windows-toolbar.cjs') $reader $driver $installed.ExtensionFolder $scratch $settings
        if ($LASTEXITCODE -ne 0) { throw 'The hosted Windows Chrome-to-tile test failed.' }
        # Chrome launches the same fixture exe as its native host to preserve peer identity.
        $withDevice = & (Join-Path $repo 'chrome/Install-ChromeReader.ps1') -ReaderPath $switchReader
        & node (Join-Path $PSScriptRoot 'cloud-windows-toolbar.cjs') $switchReader $driver $withDevice.ExtensionFolder $scratch $settings --switch
        if ($LASTEXITCODE -ne 0) { throw 'The hosted desktop player did not keep the active read across the app switch.' }
        # Physical mouse input can prevent later synthetic windows taking foreground on Windows.
        & node (Join-Path $PSScriptRoot 'cloud-tracker.cjs') $trackingDriver $reader $scratch --paragraph
        if ($LASTEXITCODE -ne 0) { throw 'The hosted paragraph Play test failed.' }
    } else {
        Write-Output 'Offline build and regressions passed. HostedDesktop runs the registered host and physical click in CI.'
    }
} finally {
    $expected = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) ("rr-cloud-windows-$nonce")))
    $actual = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($actual -ne $expected) { throw 'Unexpected temporary directory.' }
    Remove-Item -LiteralPath $actual -Recurse -Force
    # The clean hosted job owns the disposable HKCU registration and settings until VM teardown.
}
