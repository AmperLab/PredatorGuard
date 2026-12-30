@echo off
cd /d "%~dp0"
dotnet publish PredatorGuard\PredatorGuard.csproj -p:PublishProfile=FolderProfile || goto :fail
dotnet publish PredatorGuard.UI\PredatorGuard.UI.csproj -p:PublishProfile=FolderProfile || goto :fail
explorer "%~dp0..\PredatorGuard-publish"
exit /b 0
:fail
pause
exit /b 1
