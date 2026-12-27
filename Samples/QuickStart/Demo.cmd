@echo off
cd /d "%~dp0"
dotnet QuartzSupervisor.Demo.dll demo %*
if errorlevel 1 pause
