# 最小客户端示例：查询状态 + 截屏
# 用法: .\scripts\demo.ps1 [-Port 5587] [-Capture]
param(
    [int]$Port = 5587,
    [switch]$Capture
)

$base = "http://127.0.0.1:$Port"

function Post($path, $body) {
    Invoke-RestMethod -Uri "$base$path" -Method Post -Body ($body | ConvertTo-Json -Compress) `
        -ContentType 'application/json'
}

$status = Invoke-RestMethod -Uri "$base/api/status"
Write-Host "游戏窗口: found=$($status.found) pid=$($status.pid) client=$($status.client.w)x$($status.client.h) foreground=$($status.foreground)"

if (-not $status.found) { exit 1 }

if (-not $status.foreground) {
    Write-Host "切前台…"
    Post '/api/focus' @{} | Out-Null
    Start-Sleep -Milliseconds 200
}

if ($Capture) {
    $shot = Post '/api/capture' @{ path = (Join-Path (Split-Path $PSScriptRoot -Parent) 'captures\demo.png') }
    Write-Host "截图: $($shot.file)"
}

# 这里放自动出牌逻辑，例如：
#   Post '/api/action/play' @{ index = 0; target = 0 }
#   Post '/api/action/endturn' @{}
#
# 注意：本示例不主动操作游戏，避免误触。