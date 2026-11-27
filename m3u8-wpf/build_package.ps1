$ErrorActionPreference = 'Stop'

# ---- 配置：仅构建便携版（green） ----
$proj    = Join-Path $PSScriptRoot 'KTM3u8DL.csproj'
$outRoot = Join-Path (Split-Path $PSScriptRoot -Parent) '_out'
$ver     = '2.0.0'
$green   = Join-Path $outRoot "KTM3u8DL-$ver-green"

function Remove-Hard([string]$path) {
    for ($i = 0; $i -lt 6; $i++) {
        if (-not (Test-Path -LiteralPath $path)) { return }
        try {
            $item = Get-Item -LiteralPath $path -Force
            if ($item.PSIsContainer) { [System.IO.Directory]::Delete($path, $true) }
            else { [System.IO.File]::Delete($path) }
        } catch { Start-Sleep -Milliseconds 400 }
    }
}

if (-not (Test-Path $outRoot)) { New-Item -ItemType Directory -Path $outRoot | Out-Null }
Get-ChildItem $outRoot -Force | ForEach-Object { Remove-Hard $_.FullName }
Remove-Hard (Join-Path $PSScriptRoot 'bin\Release')

function Trim-CultureDirs([string]$dir) {
    Get-ChildItem $dir -Directory | Where-Object {
        $_.Name -match '^[a-z]{2}(-[A-Za-z]{2,4})?$' -and $_.Name -notin @('zh-CN', 'en-US')
    } | ForEach-Object { Remove-Hard $_.FullName }
}

'[1/3] publishing green (portable) ...'
& dotnet publish $proj -c Release --self-contained false -o $green --nologo -v q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'green publish failed' }

New-Item -ItemType File -Path (Join-Path $green 'portable.flag') -Force | Out-Null
Trim-CultureDirs $green

foreach ($n in @('config', 'logs', 'download', 'error.log', 'settings.json')) {
    Remove-Hard (Join-Path $green $n)
}

foreach ($n in @(
        'KTM3u8DL.Core.deps.json',
        'KTM3u8DL.Core.runtimeconfig.json',
        'KTM3u8DL.Core.dll.config',
        'KTM3u8DL.Core.exe')) {
    Remove-Hard (Join-Path $green $n)
}

'[2/3] zipping ...'
$zipGreen = Join-Path $outRoot "KTM3u8DL-$ver-green.zip"
Remove-Hard $zipGreen
Compress-Archive -Path $green -DestinationPath $zipGreen

'[3/3] done'
Get-ChildItem (Join-Path $outRoot '*.zip') | ForEach-Object {
    '{0,-32} {1,6:N1} MB' -f $_.Name, ($_.Length / 1MB)
}
