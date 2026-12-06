@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Deploy-Hbox.ps1" -PromptCredential %*
pause
