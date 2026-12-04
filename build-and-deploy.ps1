param([switch]$NoRestart)

# 一键编译 + 部署（本机 DESKTOP-A7M8FRO）
# 源码: D:\DOUBAO\zhiniaoxuexi\源码    运行: D:\DOUBAO\zhiniaoxuexi\知鸟学习助手
$ErrorActionPreference = 'Stop'

$src = Split-Path -Parent $MyInvocation.MyCommand.Path
$app = Join-Path (Split-Path $src -Parent) '知鸟学习助手'
$exe = Join-Path $app 'ZhiNiaoAll.exe'

$dnSys = 'C:\Program Files\dotnet'
$dnPortable = 'C:\Users\28493\.znbuild\dotnet8'
if (Test-Path "$dnSys\dotnet.exe") { $dn = $dnSys }
elseif (Test-Path "$dnPortable\dotnet.exe") { $dn = $dnPortable }
else { throw "没找到 dotnet SDK（$dnSys 或 $dnPortable）" }
$env:DOTNET_ROOT = $dn
$env:PATH = "$dn;$env:PATH"

Push-Location $src
try {
    & dotnet publish -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none `
        -o "$src\publish"
    if ($LASTEXITCODE -ne 0) { throw "编译失败，未部署" }

    Get-Process ZhiNiaoAll -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 3
    Copy-Item $exe "$exe.old" -Force -ErrorAction SilentlyContinue
    Copy-Item "$src\publish\ZhiNiaoAll.exe" $exe -Force
    "已部署: {0:N0} 字节  {1}" -f (Get-Item $exe).Length, (Get-Item $exe).LastWriteTime

    if (-not $NoRestart) {
        Start-Process -FilePath $exe -WorkingDirectory $app
        Start-Sleep -Seconds 8
        '--- runner-nc.log 末尾 ---'
        Get-Content (Join-Path $app 'runner-nc.log') -Tail 6 -ErrorAction SilentlyContinue
    }
}
finally { Pop-Location }
