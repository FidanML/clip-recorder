@echo off
rem Builds dist\ClipRecorder-Setup.exe: one file with the app, ffmpeg and an uninstaller.
rem ffmpeg.exe is taken from bin\ffmpeg.exe if present, otherwise from the PATH. Its LICENSE must lie in installer\ffmpeg-LICENSE.txt.
setlocal
cd /d "%~dp0.."
call "%~dp0..\build.cmd" || exit /b 1

set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set OPTS=/nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe /win32icon:assets\icon.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.IO.Compression.dll /r:Microsoft.CSharp.dll

set FFMPEG=bin\ffmpeg.exe
if not exist "%FFMPEG%" for /f "delims=" %%i in ('where ffmpeg') do if not defined FOUND (set "FFMPEG=%%i" & set FOUND=1)
if not exist "%FFMPEG%" (echo ffmpeg.exe not found & exit /b 1)
if not exist installer\ffmpeg-LICENSE.txt (echo installer\ffmpeg-LICENSE.txt is missing & exit /b 1)

if not exist dist\stage mkdir dist\stage
del /q dist\stage\* 2>nul
%CSC% %OPTS% /out:dist\stage\Uninstall.exe installer\Setup.cs || exit /b 1
copy /y bin\ClipRecorder.exe dist\stage\ >nul || exit /b 1
copy /y "%FFMPEG%" dist\stage\ffmpeg.exe >nul || exit /b 1
copy /y installer\LIESMICH.txt dist\stage\ >nul
copy /y installer\ffmpeg-LICENSE.txt dist\stage\ >nul

if exist dist\payload.zip del dist\payload.zip
powershell -NoProfile -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::CreateFromDirectory('dist\stage', 'dist\payload.zip', 'Optimal', $false)" || exit /b 1
%CSC% %OPTS% /resource:dist\payload.zip,payload.zip /out:dist\ClipRecorder-Setup.exe installer\Setup.cs || exit /b 1
echo Built dist\ClipRecorder-Setup.exe
