@echo off
REM Build script for SQLTriage - Self-Contained Optimized
REM No runtime dependencies required
REM Expected size: about 400 MB. The single-file bundle is UNCOMPRESSED on purpose (SQLTriage.csproj,
REM ReleaseBundleCompressionTests): measured 2026-10-12 on build 4507, the exe is 409 MB full+private and
REM 392 MB community, and the zip grows only about 1 percent, while each running process saves the 231 MB
REM private copy a compressed bundle inflates.

echo Building SQLTriage (Self-Contained Optimized)...
echo.

dotnet publish SQLTriage.csproj ^
  -c Release ^
  -r win-x64 ^
  --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=false ^
  -o publish\self-contained

echo.
echo Build complete! Output: publish\self-contained\
echo Size: about 400 MB (uncompressed single file)
echo Prerequisites: None (includes .NET Runtime)
echo.
pause
