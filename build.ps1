$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $root
try {
    $csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path $csc)) {
        throw "csc.exe not found at $csc"
    }
    & $csc /nologo /optimize+ /utf8output /r:System.Web.Extensions.dll /r:System.Drawing.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Xml.dll /r:System.Xml.Linq.dll /win32icon:assets\icons\yingpibao.ico /out:YingPiBao.exe src\Program.cs src\RosterParser.cs src\DeepSeekClient.cs src\AnswerSheetPdf.cs src\CanonScanner.cs src\OmrVisionEngine.cs src\GradingManager.cs src\ScanServer.cs src\AnalyticsEngine.cs src\AnnotationPdf.cs
    if ($LASTEXITCODE -ne 0) {
        throw "Compilation failed with exit code $LASTEXITCODE"
    }
    Write-Output "Build succeeded: $(Join-Path $root 'YingPiBao.exe')"

    & $csc /nologo /optimize+ /utf8output /target:winexe /r:System.Web.Extensions.dll /r:System.ServiceProcess.dll /win32icon:assets\icons\yingpibao.ico /out:YingPiBaoWatchdog.exe src\Watchdog.cs
    if ($LASTEXITCODE -ne 0) {
        throw "Watchdog compilation failed with exit code $LASTEXITCODE"
    }
    Write-Output "Build succeeded: $(Join-Path $root 'YingPiBaoWatchdog.exe')"
}
finally {
    Pop-Location
}
