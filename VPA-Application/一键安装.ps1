 # ====================================================================
  #  VisionPro x Claude 自动化助手 一键安装程序
  # ====================================================================
  Write-Host "=============================================" -ForegroundColor Cyan
  Write-Host "  VisionPro x Claude 自动化助手 一键安装程序 " -ForegroundColor Cyan
  Write-Host "=============================================" -ForegroundColor Cyan

  # 1. 定义安装路径（自动获取当前脚本路径，复制到系统安全的 AppData 目录）
  $InstallDir = "$env:APPDATA\VisionPro_AI_Toolkit"
  $SourceBinDir = "$PSScriptRoot\bin"
  $SourceSkillDir = "$PSScriptRoot\skills\visionpro-expert"

  # ====================================================================
  # [模块 1] 深度环境检测：VisionPro 运行库 (GAC 探针)
  # ====================================================================
  Write-Host "正在检测 VisionPro 运行环境..."
  $vproFound = $false

  # 检查环境变量
  if ($env:VPRO_ROOT -ne $null) {
      $vproFound = $true
      Write-Host "-> 检测到 VPRO_ROOT 环境变量: $($env:VPRO_ROOT)" -ForegroundColor Green
  }

  # 检查系统全局缓存 GAC
  $gacPath32 = "C:\Windows\Microsoft.NET\assembly\GAC_32\Cognex.VisionPro"
  $gacPath64 = "C:\Windows\Microsoft.NET\assembly\GAC_64\Cognex.VisionPro"
  $gacPathMSIL = "C:\Windows\Microsoft.NET\assembly\GAC_MSIL\Cognex.VisionPro"

  if (Test-Path $gacPath32 -or Test-Path $gacPath64 -or Test-Path $gacPathMSIL) {
      $vproFound = $true
      Write-Host "-> 在系统 GAC 中检测到 Cognex.VisionPro 核心组件" -ForegroundColor Green
  }

  if (-not $vproFound) {
      Write-Host "=======================================================" -ForegroundColor Red
      Write-Host " [严重错误] 未检测到有效的 Cognex VisionPro 安装环境！" -ForegroundColor Red
      Write-Host " 本工具必须依赖本机的 VisionPro 9.0 或以上版本运行库。" -ForegroundColor Red
      Write-Host " 请确保您的电脑已正确安装并授权了 VisionPro 软件。" -ForegroundColor Red
      Write-Host "=======================================================" -ForegroundColor Red
      Pause
      exit
  }

  # ====================================================================
  # [模块 2] 检查 Claude Code 是否安装
  # ====================================================================
  Write-Host "正在检测 Claude CLI 环境..."
  try {
      # 尝试执行 claude 命令测试环境
      $claudeVersion = (claude --version) 2>$null
      if ($LASTEXITCODE -eq 0 -or $claudeVersion) {
          Write-Host "-> 检测到 Claude Code 已安装" -ForegroundColor Green
      } else {
          throw "Claude command failed"
      }
  } catch {
      Write-Host "=======================================================" -ForegroundColor Red
      Write-Host " [环境缺失] 未检测到 Claude Code！" -ForegroundColor Red
      Write-Host " 请先安装 Node.js，然后打开终端运行命令：" -ForegroundColor Yellow
      Write-Host " npm install -g @anthropic-ai/claude-code" -ForegroundColor Cyan
      Write-Host " 安装完成并登录后，再次运行本安装脚本。" -ForegroundColor Yellow
      Write-Host "=======================================================" -ForegroundColor Red
      Pause
      exit
  }

  # ====================================================================
  # [模块 3] 部署文件到 APPDATA (隔离用户误删)
  # ====================================================================
  Write-Host "正在部署核心驱动与知识库到 $InstallDir..."
  if (Test-Path $InstallDir) {
      Write-Host "-> 发现旧版本，正在清理..."
      Remove-Item -Recurse -Force $InstallDir
  }
  New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
  Copy-Item -Path "$SourceBinDir\*" -Destination $InstallDir -Recurse -Force
  Write-Host "-> 文件复制完成" -ForegroundColor Green

  # ====================================================================
  # [模块 4] 向 Claude 注册 MCP 服务器 (全局作用域)
  # ====================================================================
  Write-Host "正在向 Claude 注册 MCP 通信接口..."
  $vppDriverExe = "$InstallDir\VppDriver.exe"
  $kbExe = "$InstallDir\mcp_vpro_walkthrough.exe"
  $kbDb = "$InstallDir\visionpro_all.db"


  # 注册 C# VisionPro 驱动
  Write-Host "-> 注册 [visionpro] 驱动端..."
  claude mcp add visionpro --scope global $vppDriverExe

  # 注册 Python KB 搜索工具（必须带上环境变量指向新位置的数据库）
  Write-Host "-> 注册 [visionpro_walkthrough] 知识库端..."
  $envArgs = "VPRO_KB_DB=$kbDb"
  claude mcp add visionpro_walkthrough --scope global --env $envArgs $kbExe

  # ====================================================================
  # [模块 5] 部署 Agent 专属提示词 Skill
  # ====================================================================
  Write-Host "正在注入专属 Agent 提示词模板..."
  $ClaudeSkillDir = "$env:USERPROFILE\.claude\skills"
  if (-Not (Test-Path $ClaudeSkillDir)) {
      New-Item -ItemType Directory -Force -Path $ClaudeSkillDir | Out-Null
  }
  # 复制整个 visionpro-expert 文件夹进去
  Copy-Item -Path $SourceSkillDir -Destination "$ClaudeSkillDir\visionpro-expert" -Recurse -Force
  Write-Host "-> 提示词注入完成" -ForegroundColor Green

  # ====================================================================
  # 成功收尾
  # ====================================================================
  Write-Host ""
  Write-Host "=======================================================" -ForegroundColor Cyan
  Write-Host " 🚀 极客工具箱：安装大功告成！" -ForegroundColor Green
  Write-Host "=======================================================" -ForegroundColor Cyan
  Write-Host " 【学员操作指南】" -ForegroundColor Yellow
  Write-Host " 1. 打开你存放 .vpp 视觉工程所在的文件夹"
  Write-Host " 2. 在地址栏输入 cmd 并回车打开黑窗口终端"
  Write-Host " 3. 输入 claude 启动 AI"
  Write-Host " 4. 在对话中输入 /visionpro-expert 召唤专属架构师！"
  Write-Host "=======================================================" -ForegroundColor Cyan
  Pause