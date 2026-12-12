@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"
if not exist "sparse-runtime\install-sparse.ps1" (
  echo 找不到 sparse-runtime 目录，请确认本脚本与 Gallery.exe 在一起。
  pause
  exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "sparse-runtime\install-sparse.ps1" -Msix "sparse-runtime\Gallery-sparse.msix" -Cer "sparse-runtime\gallery.cer" -ExternalDir "%CD%"
echo.
if %ERRORLEVEL% EQU 0 (
  echo 完成。请重新启动 Gallery，锁屏设置即可使用。
) else (
  echo 注册失败，请以管理员身份运行本脚本后重试。
)
pause
