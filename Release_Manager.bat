@echo off
chcp 65001 >NUL
title Stronghold Legends — Release Manager
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0release.ps1"
echo.
pause
