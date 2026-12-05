[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ReaderPath,
    [switch]$StageOnly
)

$ErrorActionPreference = 'Stop'
if (-not $StageOnly) {
    if (-not $ReaderPath) { $ReaderPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'Codex Reply Reader.exe' }
    $reader = (Get-Item -LiteralPath $ReaderPath).FullName
}
$appFolder = Join-Path $env:LOCALAPPDATA 'CodexReplyReader'
$extensionFolder = Join-Path $appFolder 'chrome-extension'
$hostName = 'com.replyreader.chrome'
$hostPath = Join-Path $appFolder "$hostName.json"
$registryPath = "Software\Google\Chrome\NativeMessagingHosts\$hostName"
$expectedId = 'ajkdkageimbgbfbcfpjpajlebbejdcek'
$manifestBytes = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'manifest.json'))
$extension = [Text.Encoding]::UTF8.GetString($manifestBytes).TrimStart([char]0xFEFF) | ConvertFrom-Json
$assets = @($extension.background.service_worker)
foreach ($group in $extension.content_scripts) {
    $assets += $group.js
    $assets += $group.css
}
$assets = @($assets | Where-Object { $_ } | Select-Object -Unique)
$package = @{}
foreach ($name in $assets) {
    # Manifest paths are relative to the extension; reject empty, dot and parent segments.
    if ($name -match '[:\\]|(^|/)\.{0,2}(/|$)') { throw "Invalid Chrome extension path: $name" }
    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $name) -PathType Leaf)) {
        throw "Missing Chrome extension file: $name"
    }
    $package[$name] = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot $name))
}
$package['manifest.json'] = $manifestBytes
$assets += 'manifest.json'
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $digest = $sha.ComputeHash([Convert]::FromBase64String($extension.key))
} finally {
    $sha.Dispose()
}
$id = -join $(foreach ($b in $digest[0..15]) {
    [char](97 + ($b -shr 4))
    [char](97 + ($b -band 15))
})
if ($id -cne $expectedId) { throw 'Extension public key does not match the Reply Reader native host.' }

# Chrome can read files during a reinstall. Publish complete assets, with the extension manifest last.
function Write-InstallFile([string]$Destination, [byte[]]$Bytes) {
    $temporary = "$Destination.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllBytes($temporary, $Bytes)
        if ([IO.File]::Exists($Destination)) {
            [IO.File]::Replace($temporary, $Destination, [System.Management.Automation.Language.NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $Destination)
        }
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

if (-not $PSCmdlet.ShouldProcess($extensionFolder, 'Stage Reply Reader Chrome files')) { return }
$userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$stageLock = [Threading.Mutex]::new($false, "Global\ReplyReader.ChromeStage.$userSid")
$acquired = $false
try {
    try { $acquired = $stageLock.WaitOne([TimeSpan]::FromSeconds(15)) }
    catch [Threading.AbandonedMutexException] { $acquired = $true }
    if (-not $acquired) { throw 'Another Reply Reader Chrome installation is still staging files. Retry in a moment.' }

    $installedManifest = Join-Path $extensionFolder 'manifest.json'
    $installedVersion = if ([IO.File]::Exists($installedManifest)) {
        (Get-Content -Raw -LiteralPath $installedManifest | ConvertFrom-Json).version
    }
    if ($installedVersion) {
        # Chrome treats missing version components as zero.
        $incoming = [version]((($extension.version.Split('.') + @('0','0','0'))[0..3]) -join '.')
        $installed = [version]((($installedVersion.Split('.') + @('0','0','0'))[0..3]) -join '.')
        if ($incoming -lt $installed) {
            throw "Cannot stage Chrome extension $($extension.version) over newer version $installedVersion."
        }
    }
    $bytesComparer = [Collections.StructuralComparisons]::StructuralEqualityComparer
    $previous = @{}
    foreach ($name in $assets) {
        $destination = Join-Path $extensionFolder $name
        if ([IO.File]::Exists($destination)) {
            $bytes = [IO.File]::ReadAllBytes($destination)
            if ($bytesComparer.Equals($package[$name], $bytes)) { continue }
            if ($installedVersion -and $incoming -eq $installed) {
                throw "Changed Chrome extension file '$name' needs a new manifest version (currently $installedVersion)."
            }
            $previous[$name] = $bytes
        } else {
            $previous[$name] = $null
        }
    }

    $written = [Collections.Generic.List[string]]::new()
    try {
        foreach ($name in $assets) {
            if (-not $previous.ContainsKey($name)) { continue }
            $destination = Join-Path $extensionFolder $name
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
            Write-InstallFile $destination $package[$name]
            $written.Add($name)
            if (-not $bytesComparer.Equals($package[$name], [IO.File]::ReadAllBytes($destination))) {
                throw "Installed extension file did not match its source: $name"
            }
        }
    } catch {
        $written.Reverse()
        foreach ($name in $written) {
            $destination = Join-Path $extensionFolder $name
            if ($null -eq $previous[$name]) { [IO.File]::Delete($destination) }
            else { Write-InstallFile $destination $previous[$name] }
        }
        throw
    }
} finally {
    if ($acquired) { $stageLock.ReleaseMutex() }
    $stageLock.Dispose()
}
if ($StageOnly) {
    [pscustomobject]@{ ExtensionFolder = $extensionFolder; ExtensionId = $id }
    return
}
if (-not $PSCmdlet.ShouldProcess($hostPath, 'Register the native host for this Windows user')) { return }
$config = [ordered]@{
    name = $hostName
    description = 'Reply Reader for Chrome'
    path = $reader
    type = 'stdio'
    allowed_origins = @("chrome-extension://$id/")
}
$manifestBytes = [Text.Encoding]::UTF8.GetBytes(($config | ConvertTo-Json))
Write-InstallFile $hostPath $manifestBytes
$registered = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($registryPath)
try {
    $registered.SetValue('', $hostPath, [Microsoft.Win32.RegistryValueKind]::String)
    $saved = Get-Content -Raw -LiteralPath $registered.GetValue('') | ConvertFrom-Json
    if ($saved.name -cne $hostName -or $saved.path -ine $reader -or $saved.type -cne 'stdio' -or
        @($saved.allowed_origins).Count -ne 1 -or $saved.allowed_origins[0] -cne "chrome-extension://$id/") {
        throw 'Could not verify the registered native host.'
    }
} finally {
    $registered.Dispose()
}
[pscustomobject]@{
    ExtensionFolder = $extensionFolder
    ExtensionId = $id
    NativeHost = $hostPath
    Reader = $reader
    NextStep = 'First install: in Chrome Manage extensions, enable Developer mode, choose Load unpacked, and select ExtensionFolder. If upgrading from before 1.7.0, reload Reply Reader once or restart Chrome. Future staged versions activate automatically when reading is idle.'
}
