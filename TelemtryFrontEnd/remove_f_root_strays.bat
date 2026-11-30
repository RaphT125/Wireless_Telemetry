@echo off
powershell -NoProfile -Command "Add-Type -AssemblyName Microsoft.VisualBasic; foreach($p in 'F:\Telemetry.Analysis','F:\Telemetry.Api','F:\Telemetry.Client','F:\Telemetry.Contracts','F:\Telemetry.Tests','F:\.vs'){ if(Test-Path -LiteralPath $p){ [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($p,'OnlyErrorDialogs','SendToRecycleBin'); Write-Host 'Moved to Recycle Bin:' $p } }"
pause
