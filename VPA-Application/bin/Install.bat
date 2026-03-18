@echo off
setlocal enabledelayedexpansion

:: 1. 自动定位当前文件夹
set "ROOT_DIR=%~dp0"
set "ROOT_DIR=%ROOT_DIR:~0,-1%"

:: 定义 EXE 和 DB 的确切位置
set "EXE_PATH=%ROOT_DIR%\bin\VppDriver.exe"
set "DB_PATH=%ROOT_DIR%\data\visionpro_all.db"

echo ====================================================
echo   VisionPro MCP 专家助手 - 一键部署工具
echo ====================================================

:: 2. 设置数据库路径环境变量（必须，因为程序内部要跨目录读取 DB）
echo [1/2] 正在配置数据库定位变量...
setx VPRO_KB_DB "%DB_PATH%" /M >nul

:: 3. 注册到 Claude (使用绝对路径)
echo [2/2] 正在向 Claude 注册 MCP 服务...
:: 注意：这里直接传 %EXE_PATH%，Claude 会把这个绝对路径写进配置文件
call claude mcp add vpro-expert "%EXE_PATH%" --scope project

echo ====================================================
echo 配置完成！
echo 数据库位置: %DB_PATH%
echo MCP 注册路径: %EXE_PATH%
echo ====================================================
pause