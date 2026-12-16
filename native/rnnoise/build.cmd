@echo off
rem Builds native\rnnoise\win-x64\rnnoise.dll from Xiph's RNNoise 0.2 source release.
rem   build.cmd <unpacked rnnoise-0.2 folder>
rem Source: https://github.com/xiph/rnnoise/releases/download/v0.2/rnnoise-0.2.tar.gz
rem   sha256 90fce4b00b9ff24c08dbfe31b82ffd43bae383d85c5535676d28b0a2b11c0d37
rem Needs Visual Studio's x64 C tools. The release's plain-C path is missing os_support.h, so this builds the SSE2
rem path (every x64 CPU has SSE2). /MT links the C runtime in, so the DLL needs only KERNEL32.
setlocal
if "%~1"=="" (echo usage: build.cmd ^<rnnoise-0.2 folder^> & exit /b 1)
set SRC=%~f1
set OUT=%~dp0win-x64
for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set VS=%%i
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
set TMPDIR=%TEMP%\leyline-rnnoise-build
if not exist "%TMPDIR%" mkdir "%TMPDIR%"
pushd "%TMPDIR%"
cl /nologo /Brepro /O2 /MT /LD /W1 /DWIN32 /DRNNOISE_BUILD /DDLL_EXPORT /D_CRT_SECURE_NO_WARNINGS ^
  /DOPUS_X86_MAY_HAVE_SSE /DOPUS_X86_MAY_HAVE_SSE2 /I"%SRC%\include" /I"%SRC%\src" ^
  "%SRC%\src\denoise.c" "%SRC%\src\rnn.c" "%SRC%\src\pitch.c" "%SRC%\src\kiss_fft.c" "%SRC%\src\celt_lpc.c" ^
  "%SRC%\src\nnet.c" "%SRC%\src\nnet_default.c" "%SRC%\src\parse_lpcnet_weights.c" "%SRC%\src\rnnoise_data.c" ^
  "%SRC%\src\rnnoise_tables.c" /Fe:rnnoise.dll /link /NOLOGO /Brepro || (popd & exit /b 1)
if not exist "%OUT%" mkdir "%OUT%"
copy /y rnnoise.dll "%OUT%\rnnoise.dll" >nul
popd
echo Built %OUT%\rnnoise.dll
