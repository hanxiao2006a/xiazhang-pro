@echo off
chcp 936 >nul
title 夏种财务专业版 服务器
cd /d "%~dp0服务器"
if not exist "XiazhangPro.Server.exe" (
  echo 未找到服务器程序 XiazhangPro.Server.exe，请确认本机安装了服务器组件（管理员电脑类型）。
  pause
  exit /b 1
)
echo 夏种财务专业版服务器启动中...
echo 关闭此窗口即停止服务器；员工客户端的服务器地址填 http://本机IP:8866（查IP运行同目录 查本机IP.bat）
echo.
XiazhangPro.Server.exe
echo.
echo 服务器已停止。
pause
