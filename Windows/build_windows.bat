@echo off
chcp 65001 >nul
echo [1/3] 正在编译并发布 Bssist 主程序 (win-x64)...
dotnet publish "%~dp0Bssist.Windows.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%~dp0publish\win-x64"
if %errorlevel% neq 0 exit /b %errorlevel%

echo [2/3] 正在打包安装器内嵌载荷...
if not exist "%~dp0Installer\Payload" mkdir "%~dp0Installer\Payload"
powershell -NoProfile -Command "$in = [IO.File]::OpenRead('%~dp0publish\win-x64\Bssist.exe'); $out = [IO.File]::Create('%~dp0Installer\Payload\Bssist.exe.gz'); $gz = New-Object IO.Compression.GZipStream($out, [IO.Compression.CompressionLevel]::Optimal); $in.CopyTo($gz); $gz.Dispose(); $out.Dispose(); $in.Dispose();"

echo [3/3] 正在编译可视化安装程序 Bssist-Setup.exe...
dotnet publish "%~dp0Installer\Bssist.Installer.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%~dp0publish\installer"
if %errorlevel% neq 0 exit /b %errorlevel%

echo 构建全部完成：%cd%\publish\installer\Bssist-Setup.exe
