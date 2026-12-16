@echo off
rem AutoNTP build script (Windows 7+, uses the .NET Framework 4.x C# compiler)
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo csc.exe not found. Install .NET Framework 4.x first.
  exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu ^
  /win32manifest:AutoNTP.manifest ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll ^
  /out:AutoNTP.exe AutoNTP.cs
if errorlevel 1 exit /b 1
echo Built AutoNTP.exe
endlocal
