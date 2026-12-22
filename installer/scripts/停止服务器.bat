@echo off
chcp 936 >nul
echo 停止夏种财务专业版服务器前，请先确认没有员工正在录入数据。
taskkill /IM XiazhangPro.Server.exe /F
echo.
echo 已执行停止（如提示找不到进程，说明服务器当前未在运行）。
pause
