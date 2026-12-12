param([Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This installation test requires a disposable GitHub-hosted Windows runner.'
}
$compiler = Join-Path 'C:\Program Files (x86)' 'Inno Setup 6\ISCC.exe'
if (-not (Test-Path $compiler)) { $compiler = (Get-Command iscc.exe).Source }
& $compiler /Qp "/DAppVersion=$Version" tools/Setup.iss
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed: $LASTEXITCODE" }
$setup = (Resolve-Path "artifacts/CrossPost-Native-$Version-win-x64-Setup.exe").Path
[IO.File]::WriteAllText("$setup.sha256", (Get-FileHash $setup -Algorithm SHA256).Hash, [Text.UTF8Encoding]::new($false))
$root = Join-Path $env:RUNNER_TEMP ("CrossPost installation " + [guid]::NewGuid())
function Invoke-SetupProcess([string]$File, [string]$Options) {
    $process = Start-Process -FilePath $File -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART $Options" -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Setup failed: $($process.ExitCode)" }
}
Add-Type -Path "$PSScriptRoot/SetupWizardCheck.cs"
$marker = "$root unused"
$wizard = Start-Process -FilePath $setup -ArgumentList ('/LANG=english /SP- /NORESTART /SUPPRESSMSGBOXES /DIR="' + $marker + '"') -PassThru
try {
    [SetupWizardCheck]::Install($marker, $root)
    if (-not $wizard.WaitForExit(30000) -or $wizard.ExitCode -ne 0 -or (Test-Path $marker)) {
        throw 'The interactive installer did not honor the chosen directory.'
    }
} finally {
    if (-not $wizard.HasExited) { $wizard.Kill($true) }
}
$manifest = Get-Content "$root/bin/native-package.json" -Raw | ConvertFrom-Json
if ($manifest.Version -ne $Version -or -not $manifest.Files.Count) { throw 'Manifest mismatch' }
foreach ($file in $manifest.Files) {
    if ((Get-FileHash (Join-Path "$root/bin" $file.Path) -Algorithm SHA256).Hash -ne $file.Sha256) {
        throw "Installed file mismatch: $($file.Path)"
    }
}
Invoke-SetupProcess "$root/unins000.exe" ''
if (Test-Path "$root/bin/CrossPost.Native.exe") { throw 'Uninstall failed' }
