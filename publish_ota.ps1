param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $false)]
    [string]$Notes = "Cập nhật tính năng và tối ưu hiệu năng OdinFlashStudio."
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$cleanVer = $Version.Trim().TrimStart('v', 'V')
$tag = "v$cleanVer"
$repoOwner = "chinene123"
$repoName = "OdinFlashStudio"

Write-Host "=== [1/5] Cập nhật phiên bản $cleanVer vào OdinFlashStudio.csproj ===" -ForegroundColor Cyan
$csprojPath = Join-Path $PSScriptRoot "OdinFlashStudio.csproj"
$csproj = Get-Content $csprojPath -Raw
$csproj = $csproj -replace '<Version>[^<]+</Version>', "<Version>$cleanVer</Version>"
$csproj = $csproj -replace '<AssemblyVersion>[^<]+</AssemblyVersion>', "<AssemblyVersion>$cleanVer.0</AssemblyVersion>"
$csproj = $csproj -replace '<FileVersion>[^<]+</FileVersion>', "<FileVersion>$cleanVer.0</FileVersion>"
Set-Content -Path $csprojPath -Value $csproj -Encoding UTF8

Write-Host "=== [2/5] Biên dịch bản Release win-x64 ===" -ForegroundColor Cyan
$releaseDir = Join-Path $PSScriptRoot "Release"
$savedUsbMem = $null
$usbMemFile = Join-Path $releaseDir "usb_port_memory.json"
if (Test-Path $usbMemFile) {
    $savedUsbMem = Get-Content $usbMemFile -Raw
}
if (Test-Path $releaseDir) {
    Get-Process -Name "OdinFlashStudio" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-Process -Name "Odin3*" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
    Remove-Item (Join-Path $releaseDir "*") -Recurse -Force -ErrorAction SilentlyContinue
}
dotnet publish "$csprojPath" -c Release -r win-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -o "$releaseDir"
if ($LASTEXITCODE -ne 0) { throw "dotnet publish thất bại!" }

# Dọn thư mục tạm OdinRuntime và cache cổng USB cục bộ trước khi đóng gói ZIP
$runtimeTmp = Join-Path $releaseDir "OdinRuntime"
if (Test-Path $runtimeTmp) { Remove-Item $runtimeTmp -Recurse -Force }
$usbMemTmp = Join-Path $releaseDir "usb_port_memory.json"
if (Test-Path $usbMemTmp) { Remove-Item $usbMemTmp -Force }

Write-Host "=== [3/5] Đóng gói OdinFlashStudio-win-x64.zip & tính SHA-256 ===" -ForegroundColor Cyan
$distDir = Join-Path $PSScriptRoot "dist_ota"
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
$zipPath = Join-Path $distDir "OdinFlashStudio-win-x64.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Compress-Archive -Path (Join-Path $releaseDir "*") -DestinationPath $zipPath -Force
if ($savedUsbMem) {
    Set-Content -Path $usbMemFile -Value $savedUsbMem -Encoding UTF8
}
$zipItem = Get-Item $zipPath
$sha256 = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "  Gói ZIP: $($zipItem.Length) bytes | SHA256: $sha256" -ForegroundColor Green

Write-Host "=== [4/5] Cập nhật ota-manifest.json & Push lên GitHub ===" -ForegroundColor Cyan
$manifestObj = [ordered]@{
    version        = $cleanVer
    title          = "OdinFlashStudio $tag"
    publishedAt    = (Get-Date).ToString("yyyy-MM-dd HH:mm")
    downloadUrl    = "https://github.com/$repoOwner/$repoName/releases/download/$tag/OdinFlashStudio-win-x64.zip"
    releasePageUrl = "https://github.com/$repoOwner/$repoName/releases/tag/$tag"
    sizeBytes      = $zipItem.Length
    sha256         = $sha256
    changelog      = $Notes
}
$manifestJson = $manifestObj | ConvertTo-Json -Depth 4
Set-Content -Path (Join-Path $PSScriptRoot "ota-manifest.json") -Value $manifestJson -Encoding UTF8

git add -A
git commit -m "Release OTA $tag - $Notes" --allow-empty
git push origin main

Write-Host "=== [5/5] Tạo GitHub Release $tag và tải gói OTA lên GitHub CDN ===" -ForegroundColor Cyan
$ErrorActionPreference = "Continue"
gh release view $tag >$null 2>&1
$releaseExists = ($LASTEXITCODE -eq 0)
$ErrorActionPreference = "Stop"

if ($releaseExists) {
    gh release upload $tag "$zipPath" --clobber
    gh release edit $tag --title "OdinFlashStudio $tag" --notes "$Notes"
} else {
    gh release create $tag "$zipPath" --title "OdinFlashStudio $tag" --notes "$Notes" --target main
}

Write-Host "`n✅ ĐÃ PHÁT HÀNH BẢN CẬP NHẬT OTA $tag THÀNH CÔNG!" -ForegroundColor Green
Write-Host "🔗 Link Release: https://github.com/$repoOwner/$repoName/releases/tag/$tag" -ForegroundColor Yellow
