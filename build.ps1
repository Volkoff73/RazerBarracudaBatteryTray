$ErrorActionPreference = "Stop"
$csc = Get-ChildItem "C:\Windows\Microsoft.NET\Framework64\v4.0*\csc.exe" | Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) { throw "csc.exe not found" }

& $csc `
    /nologo `
    /target:winexe `
    /optimize+ `
    /out:"BarracudaBatteryTray.exe" `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Windows.Forms.dll `
    src\AssemblyInfo.cs src\Hid.cs src\Protocol.cs src\Program.cs

Write-Host "Built BarracudaBatteryTray.exe successfully."
