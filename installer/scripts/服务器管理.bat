@echo off
chcp 936 >nul
title 夏种财务服务器管理
if exist "%~dp0服务器\XiazhangPro.ServerManager.exe" (
  start "" "%~dp0服务器\XiazhangPro.ServerManager.exe"
  exit /b 0
)
if exist "%~dp0服务器-管理员笔记本\XiazhangPro.ServerManager.exe" (
  start "" "%~dp0服务器-管理员笔记本\XiazhangPro.ServerManager.exe"
  exit /b 0
)
if exist "%~dp0XiazhangPro.ServerManager.exe" (
  start "" "%~dp0XiazhangPro.ServerManager.exe"
  exit /b 0
)
echo 未找到服务器管理界面 XiazhangPro.ServerManager.exe，请确认本机安装了服务器组件（管理员电脑）。
echo 绿色版：本文件应放在解压包根目录，与「服务器-管理员笔记本」文件夹同级。
pause
