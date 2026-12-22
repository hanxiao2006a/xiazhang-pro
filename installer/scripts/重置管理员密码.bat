@echo off
chcp 936 >nul
title 夏种财务专业版 重置管理员密码
if exist "%~dp0服务器\XiazhangPro.Server.exe" cd /d "%~dp0服务器"
if exist "%~dp0服务器-管理员笔记本\XiazhangPro.Server.exe" cd /d "%~dp0服务器-管理员笔记本"
if not exist "XiazhangPro.Server.exe" (
  echo 未找到服务器程序 XiazhangPro.Server.exe，请确认本机安装了服务器组件（管理员电脑）。
  echo 免安装版：把本文件放到服务器程序所在文件夹的上一层，或在服务器文件夹里运行：
  echo   XiazhangPro.Server.exe --reset-admin
  pause
  exit /b 1
)
echo 即将把两个管理员账号 hecunzhen 和 admin 的密码恢复为初始密码。
echo 请先关闭正在运行的服务器黑窗口，再按任意键继续；不想重置直接关掉本窗口。
pause >nul
XiazhangPro.Server.exe --reset-admin
echo.
echo 服务器已启动并完成重置（黑窗口保持开着即服务器运行中）。
echo 请用初始密码登录客户端（admin / admin123，或 hecunzhen 用与 HTML 版管理员相同的初始密码），登录后立即修改密码。
pause
