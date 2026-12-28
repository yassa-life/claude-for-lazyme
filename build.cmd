@echo off
rem Builds AgentTracker.exe with the C# compiler that is part of Windows. "build test" runs the checks instead.
setlocal
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if /i "%1"=="test" goto test
"%FW%\csc.exe" /nologo /optimize /platform:x64 /target:winexe /out:AgentTracker.exe /win32icon:tracker.ico /win32manifest:app.manifest ^
 /resource:Dashboard.xaml /resource:Widget.xaml /resource:Taskbar.xaml /resource:Styles.xaml /lib:"%FW%\WPF" ^
 /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:UIAutomationClient.dll /r:UIAutomationTypes.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
 App.cs Scanner.cs Native.cs
if errorlevel 1 exit /b 1
echo Built %CD%\AgentTracker.exe
exit /b 0
:test
"%FW%\csc.exe" /nologo /platform:x64 /out:"%TEMP%\agent-tracker-test.exe" /r:System.Web.Extensions.dll Test.cs Scanner.cs Native.cs || exit /b 1
"%TEMP%\agent-tracker-test.exe"
