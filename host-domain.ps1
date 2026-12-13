# Seven or Bust — local domain setup + server host
# Run this from an ELEVATED PowerShell (right-click PowerShell -> Run as administrator),
# or from an existing admin prompt:
#   powershell -ExecutionPolicy Bypass -File .\host-domain.ps1
#
# What it does:
# 1) Adds  127.0.0.1 sevenor.bust  to your hosts file (so http://sevenor.bust:8787 works on this machine).
# 2) Builds and runs the dedicated server.
#
# Note: ".bust" is not a delegated public TLD, so sevenor.bust cannot be registered
# as a real internet domain. For a public site, register a real domain you own
# (e.g. sevenorbust.com), point its DNS A record at your server machine, open
# port 8787 (or reverse-proxy it on 80/443), and share that URL instead.

$ErrorActionPreference = 'Stop'
$hostsPath = "$env:SystemRoot\System32\drivers\etc\hosts"
$entry = '127.0.0.1 sevenor.bust'

$existing = Get-Content -Path $hostsPath -ErrorAction SilentlyContinue
if ($existing -match 'sevenor\.bust') {
    Write-Host 'sevenor.bust is already in your hosts file.'
} else {
    try {
        Add-Content -Path $hostsPath -Value "`r`n$entry" -ErrorAction Stop
        Write-Host "Added to hosts: $entry"
    } catch {
        Write-Warning 'Could not write to hosts file (need Administrator). Re-run this script from an elevated PowerShell.'
        throw
    }
}

Set-Location -LiteralPath $PSScriptRoot
Write-Host ''
Write-Host 'Starting the Seven or Bust dedicated server...'
Write-Host '  Local:  http://localhost:8787/'
Write-Host '  Domain: http://sevenor.bust:8787/'
Write-Host 'Press Ctrl+C to stop.'
dotnet run --project server/Server.csproj
