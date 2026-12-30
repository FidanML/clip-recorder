@echo off
rem Uses the C# compiler that ships with Windows. No SDK needed.
cd /d "%~dp0"
if not exist bin mkdir bin
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe /win32icon:assets\icon.ico /out:bin\ClipRecorder.exe /r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\System.Speech.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll /r:System.Xaml.dll /r:Microsoft.VisualBasic.dll /r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\PresentationFramework.dll /r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\PresentationCore.dll /r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\WindowsBase.dll /resource:src\Theme.xaml,Theme.xaml /resource:src\Main.xaml,Main.xaml /resource:src\Teach.xaml,Teach.xaml /resource:src\Welcome.xaml,Welcome.xaml src\*.cs
