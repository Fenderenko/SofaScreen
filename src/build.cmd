@echo off
rem Builds SofaScreen.exe next to this folder. Needs the .NET SDK (any version from 6) for the C# compiler.
setlocal
set CSC=
for /d %%d in ("%ProgramFiles%\dotnet\sdk\*") do if exist "%%d\Roslyn\bincore\csc.dll" set "CSC=%%d\Roslyn\bincore\csc.dll"
if not defined CSC echo .NET SDK not found & exit /b 1
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
cd /d "%~dp0"
dotnet "%CSC%" /nologo /noconfig /nostdlib /langversion:latest /optimize+ /nowarn:1701,1702 /target:winexe /platform:x64 /main:Program /out:..\SofaScreen.exe ^
  /win32icon:SofaScreen.ico /win32manifest:app.manifest /resource:Window.xaml,Window.xaml /resource:SofaScreen.ico,SofaScreen.ico ^
  /r:"%FW%\mscorlib.dll" /r:"%FW%\System.dll" /r:"%FW%\System.Core.dll" /r:"%FW%\System.Xaml.dll" /r:"%FW%\System.Xml.dll" /r:"%FW%\System.Drawing.dll" /r:"%FW%\System.Windows.Forms.dll" ^
  /r:"%FW%\System.Web.Extensions.dll" /r:"%FW%\Microsoft.CSharp.dll" /r:"%FW%\System.IO.Compression.dll" /r:"%FW%\System.IO.Compression.FileSystem.dll" /r:"%FW%\WPF\WindowsBase.dll" /r:"%FW%\WPF\PresentationCore.dll" /r:"%FW%\WPF\PresentationFramework.dll" *.cs
exit /b %ERRORLEVEL%