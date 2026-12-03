<#
.SYNOPSIS
  讓 api 容器信任本機的 HTTPS 攔截根憑證（防毒軟體、公司 proxy）。

.DESCRIPTION
  有些防毒軟體（例如 Kaspersky）或公司網路會攔截 HTTPS，用自己的根憑證重新簽發網站憑證。
  Windows 信任這個根憑證，但容器裡的 Linux 不信任，代理呼叫 AI 服務時會出現：
    The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot

  這支腳本會：
  1. 從 Windows 憑證存放區找出主旨符合 -SubjectLike 的根憑證（只取公開憑證，沒有私鑰）。
  2. 取出 aspnet 映像檔內建的 CA 清單，加上這張根憑證，存成 certs/local/ca-bundle.crt。
  3. 產生 docker-compose.override.yml，把這份清單掛進 api 容器。

  兩個產生的檔案都只屬於這台電腦，已列在 .gitignore。要還原：刪掉這兩個檔案後
  執行 docker compose up -d --force-recreate api。

.EXAMPLE
  .\scripts\trust-local-ca.ps1
  .\scripts\trust-local-ca.ps1 -SubjectLike "Corp Proxy Root"
#>
param(
    [string]$SubjectLike = "Kaspersky",
    [string]$BaseImage = "mcr.microsoft.com/dotnet/aspnet:9.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent

$cert = @(Get-ChildItem Cert:\CurrentUser\Root, Cert:\LocalMachine\Root |
    Where-Object { $_.Subject -like "*$SubjectLike*" } |
    Sort-Object Thumbprint -Unique)
if ($cert.Count -eq 0) { throw "找不到主旨含「$SubjectLike」的根憑證。" }
if ($cert.Count -gt 1) { throw "找到 $($cert.Count) 張符合的根憑證，請用更精確的 -SubjectLike。" }
$cert = $cert[0]
Write-Host "根憑證：$($cert.Subject)（thumbprint $($cert.Thumbprint)，到期 $($cert.NotAfter.ToString('yyyy-MM-dd'))）"

$pem = "-----BEGIN CERTIFICATE-----`n" +
    [Convert]::ToBase64String($cert.RawData, [Base64FormattingOptions]::InsertLineBreaks).Replace("`r`n", "`n") +
    "`n-----END CERTIFICATE-----`n"

$base = (docker run --rm --entrypoint cat $BaseImage /etc/ssl/certs/ca-certificates.crt) -join "`n"
if ($LASTEXITCODE -ne 0 -or $base -notmatch "BEGIN CERTIFICATE") { throw "無法從 $BaseImage 取出 CA 清單（Docker 是否已啟動？）" }

$certDir = Join-Path $root "certs\local"
New-Item -ItemType Directory -Force $certDir | Out-Null
$bundle = Join-Path $certDir "ca-bundle.crt"
[IO.File]::WriteAllText($bundle, $base.TrimEnd() + "`n" + "# Local HTTPS inspection root: $($cert.Subject)`n" + $pem, [Text.UTF8Encoding]::new($false))
Write-Host "已產生 $bundle"

$override = Join-Path $root "docker-compose.override.yml"
$yaml = @"
# 由 scripts/trust-local-ca.ps1 產生，只屬於這台電腦（已列在 .gitignore）。
# 讓 api 容器信任本機的 HTTPS 攔截根憑證：$($cert.Subject)
services:
  api:
    volumes:
      - ./certs/local/ca-bundle.crt:/etc/ssl/certs/ca-certificates.crt:ro
"@
[IO.File]::WriteAllText($override, $yaml.Replace("`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
Write-Host "已產生 $override"
Write-Host "下一步：docker compose up -d --force-recreate api"
