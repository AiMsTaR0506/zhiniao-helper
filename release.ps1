# 一键发版：改版本号 -> 编译部署 -> 建 GitHub release -> 上传 exe
# 用法： .\release.ps1 -Ver 1.1.4 -Note "修复xxx"
param(
    [Parameter(Mandatory = $true)][string]$Ver,
    [string]$Note = "",
    [string]$TokenFile = "D:\DOUBAO\zhiniaoxuexi\.github-token",
    [string]$Repo = "AiMsTaR0506/zhiniao-helper",
    [string]$Exe = "D:\DOUBAO\zhiniaoxuexi\知鸟学习助手\ZhiNiaoAll.exe"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $root "ZhiNiaoAll.csproj"

# 1) 版本号
$old = (Select-String -Path $csproj -Pattern '<Version>([\d\.]+)</Version>').Matches[0].Groups[1].Value
(Get-Content $csproj -Raw) `
    -replace '<Version>[\d\.]+</Version>', "<Version>$Ver</Version>" `
    -replace '<FileVersion>[\d\.]+</FileVersion>', "<FileVersion>$Ver.0</FileVersion>" `
    -replace '<AssemblyVersion>[\d\.]+</AssemblyVersion>', "<AssemblyVersion>$Ver.0</AssemblyVersion>" |
    Set-Content $csproj -Encoding utf8
Write-Host "版本 $old -> $Ver"

# 2) 编译 + 部署
Push-Location $root
& .\build-and-deploy.ps1 2>&1 | Select-String -Pattern 'error CS|已部署' | ForEach-Object { $_.Line }
Pop-Location
$size = (Get-Item $Exe).Length
Write-Host "打包完毕 $size 字节"

# 3) 建 release
$tok = (Get-Content $TokenFile -Raw).Trim()
$h = @{ Authorization = "token $tok"; 'User-Agent' = 'zhiniao' }
if (-not $Note) { $Note = "v$Ver" }
$body = @{ tag_name = "v$Ver"; name = "v$Ver"; body = $Note; draft = $false; prerelease = $false } | ConvertTo-Json
$rel = Invoke-RestMethod "https://api.github.com/repos/$Repo/releases" -Method Post -Headers $h -Body $body -ContentType 'application/json' -TimeoutSec 60
Write-Host "release v$Ver 已创建"

# 4) 传资产（客户端只认这个名字）
$up = ($rel.upload_url -replace '\{.*\}$', '') + '?name=ZhiNiaoAll.exe'
$hh = @{ Authorization = "token $tok"; 'User-Agent' = 'zhiniao'; 'Content-Type' = 'application/octet-stream' }
$asset = Invoke-RestMethod $up -Method Post -Headers $hh -InFile $Exe -TimeoutSec 1800
Write-Host "资产已上传 $($asset.size) 字节"
Write-Host "下载地址 https://github.com/$Repo/releases/latest"
