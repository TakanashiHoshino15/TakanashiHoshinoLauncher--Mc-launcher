param(
    [string]$Version = '0.6.7',
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) '发行包')
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$outputRoot = [IO.Path]::GetFullPath($OutputDirectory)
$packageName = "THL-$Version-win-x64"
$stagingRoot = Join-Path $outputRoot "$packageName-staging"
$launcherRoot = Join-Path $stagingRoot 'THL'
$zipPath = Join-Path $outputRoot "$packageName.zip"

# 每次从源码发布一份干净副本。拒绝覆盖已有包，避免把旧文件或本机数据混进新包。
if ((Test-Path -LiteralPath $stagingRoot) -or (Test-Path -LiteralPath $zipPath)) {
    throw "发行包已存在：$packageName。请换版本号，或先检查并手动移走旧包。"
}
New-Item -ItemType Directory -Path $launcherRoot -Force | Out-Null

function Publish-Component([string]$Project, [string]$Destination) {
    & dotnet publish (Join-Path $projectRoot $Project) -c Release -r win-x64 `
        --self-contained true -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None -p:DebugSymbols=false -o $Destination --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw "发布失败：$Project" }
}

Publish-Component 'src\THL.Launcher\THL.Launcher.csproj' (Join-Path $launcherRoot 'service')
Publish-Component 'src\THL.Desktop\THL.Desktop.csproj' $launcherRoot
Publish-Component 'src\THL.Relay\THL.Relay.csproj' (Join-Path $launcherRoot 'relay')

Copy-Item -LiteralPath (Join-Path $projectRoot 'docs\公开发行版使用说明.txt') `
    -Destination (Join-Path $launcherRoot '使用说明.txt')
Copy-Item -LiteralPath (Join-Path $projectRoot 'docs\联机使用说明.txt') `
    -Destination (Join-Path $launcherRoot '联机使用说明.txt')

# 发布包不能带任何测试账号、皮肤、路径配置或调试符号。
$forbidden = Get-ChildItem -LiteralPath $launcherRoot -Recurse -Force | Where-Object {
    $_.FullName -match '[\\/]data([\\/]|$)' -or
    $_.Name -eq 'launcher-config.json' -or
    $_.Extension -in @('.pdb', '.log')
}
if ($forbidden) {
    throw ('发布目录含本机数据或调试文件：' + ($forbidden.FullName -join ', '))
}
foreach ($required in @('THL.Desktop.exe','service\THL.Launcher.exe',
        'service\wwwroot\index.html','relay\THL.Relay.exe','使用说明.txt','联机使用说明.txt')) {
    if (-not (Test-Path -LiteralPath (Join-Path $launcherRoot $required) -PathType Leaf)) {
        throw "发行包缺少必要文件：$required"
    }
}

Compress-Archive -LiteralPath $launcherRoot -DestinationPath $zipPath -CompressionLevel Optimal
$hash = Get-FileHash -LiteralPath $zipPath -Algorithm SHA256
Write-Output "ZIP: $zipPath"
Write-Output "大小: $((Get-Item -LiteralPath $zipPath).Length) 字节"
Write-Output "SHA256: $($hash.Hash)"
