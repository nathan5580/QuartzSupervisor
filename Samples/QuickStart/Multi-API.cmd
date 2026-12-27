@echo off
cd /d "%~dp0"
dotnet QuartzSupervisor.Demo.dll multi %*
if errorlevel 1 pause
