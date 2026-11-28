param(
    [string]$Destination = (Join-Path (Split-Path -Parent $PSScriptRoot) '启动器发行版'),
    [string]$GameRoot = ''
)
$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot

# 发布只是更新程序文件，不清空发布目录，也不覆盖已经使用的账户与实例配置。
# 学习重点：param 参数、Join-Path、调用外部程序后检查 LASTEXITCODE。
function Test-FullyQualifiedWindowsPath([string]$Value) {
    return $Value -match '^[A-Za-z]:[\\/]' -or $Value -match '^\\\\[^\\]+\\[^\\]+'
}
if (-not (Test-FullyQualifiedWindowsPath $Destination) -or
    ($GameRoot -and -not (Test-FullyQualifiedWindowsPath $GameRoot))) {
    throw '发布目录必须是绝对路径；指定游戏目录时也必须使用绝对路径。'
}
if ($GameRoot -and -not (Test-Path -LiteralPath $GameRoot -PathType Container)) {
    throw "游戏目录不存在：$GameRoot"
}
$resolvedDestination = [IO.Path]::GetFullPath($Destination)
$runningProgram = Get-Process -Name 'THL.Desktop','THL.Launcher','THL.Relay' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($resolvedDestination + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase) }
if ($runningProgram) { throw '请先关闭发布目录中的 THL 窗口和本地服务，再运行发布脚本。' }
New-Item -ItemType Directory -Path $Destination -Force | Out-Null
$serviceDirectory = Join-Path $Destination 'service'
& dotnet publish (Join-Path $projectDirectory 'src\THL.Launcher\THL.Launcher.csproj') `
    -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -o $serviceDirectory --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw '本地服务发布失败。' }
& dotnet publish (Join-Path $projectDirectory 'src\THL.Desktop\THL.Desktop.csproj') `
    -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -o $Destination --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw '桌面客户端发布失败。' }
$relayDirectory = Join-Path $Destination 'relay'
& dotnet publish (Join-Path $projectDirectory 'src\THL.Relay\THL.Relay.csproj') `
    -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -o $relayDirectory --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw '联机中继发布失败。' }

# 新目录只导入本地实例、设置和官方元数据 pin；微软授权由目标程序自行保存。
# 已有目录保留自己的状态，避免用源码测试数据覆盖用户后来添加的实例。
$sourceState = Join-Path $projectDirectory 'src\THL.Launcher\data'
$publishedState = Join-Path $serviceDirectory 'data'
New-Item -ItemType Directory -Path $publishedState -Force | Out-Null
foreach ($fileName in @('launcher.json','settings.json')) {
    $sourceFile = Join-Path $sourceState $fileName
    $targetFile = Join-Path $publishedState $fileName
    if ((Test-Path -LiteralPath $sourceFile) -and -not (Test-Path -LiteralPath $targetFile)) {
        Copy-Item -LiteralPath $sourceFile -Destination $targetFile
    }
}
$sourcePins = Join-Path $sourceState 'metadata-pins'
$targetPins = Join-Path $publishedState 'metadata-pins'
if (Test-Path -LiteralPath $sourcePins) {
    New-Item -ItemType Directory -Path $targetPins -Force | Out-Null
    foreach ($pinFile in Get-ChildItem -LiteralPath $sourcePins -File) {
        $targetPin = Join-Path $targetPins $pinFile.Name
        if (-not (Test-Path -LiteralPath $targetPin)) {
            Copy-Item -LiteralPath $pinFile.FullName -Destination $targetPin
        }
    }
}
$configurationPath = Join-Path $Destination 'launcher-config.json'
if ($GameRoot -and -not (Test-Path -LiteralPath $configurationPath)) {
    @{ mode = 'manual'; gameRoot = [IO.Path]::GetFullPath($GameRoot) } | ConvertTo-Json |
        Set-Content -LiteralPath $configurationPath -Encoding utf8
}
Copy-Item -LiteralPath (Join-Path $projectDirectory 'docs\发布版使用说明.txt') `
    -Destination (Join-Path $Destination '使用说明.txt') -Force
Copy-Item -LiteralPath (Join-Path $projectDirectory 'docs\联机使用说明.txt') `
    -Destination (Join-Path $Destination '联机使用说明.txt') -Force
Write-Output "发布完成：$(Join-Path $Destination 'THL.Desktop.exe')"
