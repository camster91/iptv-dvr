# Stops and removes the service. Recordings and settings stay where they are.
#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$name = 'IPTV DVR'
if (-not (Get-Service -Name $name -ErrorAction SilentlyContinue)) { throw "There is no service called $name." }
Stop-Service -Name $name
& "$env:SystemRoot\System32\sc.exe" delete $name | Out-Null
Write-Host 'The service is gone. Your recordings and settings are still there.'
