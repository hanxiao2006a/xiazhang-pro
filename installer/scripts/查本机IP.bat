@echo off
chcp 936 >nul
echo 本机局域网 IPv4 地址如下，员工客户端服务器地址填 http://该IP:8866 ：
echo.
ipconfig | findstr /C:"IPv4"
echo.
echo 全部网卡信息：
ipconfig
pause
