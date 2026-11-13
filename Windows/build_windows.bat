@echo off
chcp 65001 >nul
echo [1/3] 正在发布 Bssist 完整运行库目录 (win-x64)...
dotnet publish "%~dp0Bssist.Windows.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o "%~dp0publish\win-x64-dir"
if %errorlevel% neq 0 exit /b %errorlevel%

echo [2/3] 正在发布 Bssist 单文件便携版 (win-x64)...
dotnet publish "%~dp0Bssist.Windows.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%~dp0publish\win-x64"
if %errorlevel% neq 0 exit /b %errorlevel%

echo [3/3] 正在使用 NSIS 编译原生 Win32 安装程序 Bssist-Setup.exe...
makensis "%~dp0Bssist-Setup.nsi"
if %errorlevel% neq 0 exit /b %errorlevel%

echo 构建全部完成：%cd%\..\Bssist-Setup.exe
