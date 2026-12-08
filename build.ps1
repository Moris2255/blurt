# Builds dist\Blurt.exe (needs the .NET SDK; the app itself only needs Windows' built-in .NET Framework 4.8).
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
dotnet build src\Blurt.csproj -c Release -nologo -v q
New-Item -ItemType Directory -Force dist, alt | Out-Null
# keep older builds in alt\ instead of overwriting them
if (Test-Path dist\Blurt.exe) {
  $v = (Get-Item dist\Blurt.exe).VersionInfo.ProductVersion
  Move-Item dist\Blurt.exe "alt\Blurt-$v-$(Get-Date -Format yyyyMMdd-HHmmss).exe"
}
Copy-Item src\bin\Release\net48\Blurt.exe dist\Blurt.exe
Get-Item dist\Blurt.exe | Select-Object Name, Length, @{n='SHA256';e={(Get-FileHash $_.FullName).Hash}}
