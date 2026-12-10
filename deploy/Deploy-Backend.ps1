[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$liara = Get-Command liara.cmd -ErrorAction Stop
& $liara.Source whoami
if ($LASTEXITCODE -ne 0) {
    throw 'Liara authentication failed. Run liara login, complete sign-in, then retry. Nothing was built or deployed.'
}

$stageScript = Join-Path $PSScriptRoot 'Stage-CloudBackupRelease.ps1'
& $stageScript | Tee-Object -Variable stageOutput
$stageLine = $stageOutput | Where-Object { $_ -is [string] -and $_.StartsWith('Staged release: ') } | Select-Object -Last 1
if (-not $stageLine) { throw 'Source staging did not complete. Nothing was deployed.' }
$sourceStage = $stageLine.Substring('Staged release: '.Length)
$descriptor = Get-Content -LiteralPath (Join-Path $sourceStage 'liara.json') -Raw | ConvertFrom-Json
if (-not ($descriptor.disks | Where-Object { $_.name -eq 'backup-keys' -and $_.mountTo -eq '/data/backup-keys' })) {
    throw 'The required durable backup-key mount is missing. Nothing was deployed.'
}

# Keep this explicit flag even though liara.json also declares the disk.
# Disk bindings are release-specific; omitting them on a later release detaches the disk.
$deploymentLog = "$sourceStage.deploy.log"
$previousErrorAction = $ErrorActionPreference
try {
    # Windows PowerShell wraps redirected native stderr as ErrorRecords.
    # Capture those messages and let the CLI exit code determine success.
    $ErrorActionPreference = 'Continue'
    & $liara.Source deploy -a lerona-api --path $sourceStage --disks backup-keys:/data/backup-keys --no-app-logs --message 'Backend release with durable backup key storage' --debug 2>&1 |
        ForEach-Object { $_.ToString() } |
        Tee-Object -FilePath $deploymentLog
    $deployExitCode = $LASTEXITCODE
}
finally {
    $ErrorActionPreference = $previousErrorAction
}
if ($deployExitCode -ne 0) {
    throw "Liara deployment exited with code $deployExitCode. Review $deploymentLog and check the release status before retrying."
}

# Liara's remote shell can be briefly unavailable after a release becomes healthy.
for ($attempt = 1; $attempt -le 6; $attempt++) {
    if ($attempt -gt 1) { Start-Sleep -Seconds 5 }
    $mountOutput = & $liara.Source shell -a lerona-api -c 'mountpoint /data/backup-keys'
    $mountExitCode = $LASTEXITCODE
    $mountLines = @($mountOutput | ForEach-Object { $_.Trim() })
    if ($mountExitCode -eq 0 -and $mountLines -contains '/data/backup-keys is a mountpoint') {
        Write-Output 'The live backup-key disk mount was verified.'
        return
    }
}
throw 'Deployment finished, but the durable backup-key disk mount was not verified after six attempts. Inspect the live release before accepting it.'
