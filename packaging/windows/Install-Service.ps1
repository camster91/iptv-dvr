# Optional: runs the DVR as a Windows service, so it records without anyone signed in.
# Use this with the zip download, from PowerShell opened as administrator. Not together with the installer:
# the service has its own account and settings, and can't read the ones of a DVR you started yourself.
#Requires -RunAsAdministrator
[CmdletBinding()]
param([string]$DataFolder = (Join-Path $env:ProgramData 'IPTV-DVR-Service'))
$ErrorActionPreference = 'Stop'
$name = 'IPTV DVR'
$program = Join-Path $PSScriptRoot 'Dvr.Host.exe'
if (-not (Test-Path -LiteralPath $program)) { throw 'Run this from the folder that holds Dvr.Host.exe.' }
if (Get-Service -Name $name -ErrorAction SilentlyContinue) { throw "There already is a service called $name. Run Remove-Service.ps1 first." }
New-Service -Name $name -DisplayName $name -Description 'Records TV from your own IPTV subscription.' -StartupType Automatic `
    -BinaryPathName ('"{0}" --Dvr:StateRoot="{1}"' -f $program, $DataFolder) | Out-Null
# Start again after a crash, or when the Settings page asks for a restart.
& "$env:SystemRoot\System32\sc.exe" failure $name reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null
Start-Service -Name $name
Write-Host "The DVR is running. Open http://localhost:18743 in your browser."
