@echo off
chcp 65001 >nul
echo [1/2] 正在编译并发布 Bssist Windows 单文件独立版 (win-x64)...
dotnet publish "%~dp0Bssist.Windows.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "%~dp0publish\win-x64"
if %errorlevel% neq 0 (
    echo 编译失败！
    exit /b %errorlevel%
)
echo [2/2] 编译完成：%cd%\publish\win-x64\Bssist.exe
