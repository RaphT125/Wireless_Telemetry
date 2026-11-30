@echo off
cd /d "%~dp0"
powershell -NoProfile -Command "Add-Type -AssemblyName Microsoft.VisualBasic; foreach ($f in @('Telemetry.Analysis\Class1.cs','Telemetry.Contracts\Class1.cs','Telemetry.Tests\UnitTest1.cs','Telemetry.Api\Telemetry.Api.http')) { if (Test-Path $f) { [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile((Resolve-Path $f).Path, 'OnlyErrorDialogs', 'SendToRecycleBin'); Write-Output ('Recycled ' + $f) } }" > cleanup_log.txt 2>&1
(goto) 2>nul & del "%~f0"
