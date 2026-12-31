@echo off
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize /out:Nitro.exe /win32manifest:app.manifest /win32icon:app.ico /r:System.ServiceProcess.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll Nitro.cs
