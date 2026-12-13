@echo off
rem FBW parity: run C++ fbw_core and the C# port (Unity FbwCore.cs) on the same inputs and compare.
rem Needs: Visual Studio C++ tools, Unity 6000.3.29f1 (bundled .NET runtime + Roslyn), Python.
setlocal
set "HERE=%~dp0"
set "OUT=%HERE%build"
rem Override with: set UNITY_EDITOR_DATA=<your Unity install>\Editor\Data
if not defined UNITY_EDITOR_DATA set "UNITY_EDITOR_DATA=%ProgramFiles%\Unity\Hub\Editor\6000.3.29f1\Editor\Data"
set "UNITY=%UNITY_EDITOR_DATA%"
set "NETRT=%UNITY%\NetCoreRuntime\shared\Microsoft.NETCore.App\6.0.21"
if not exist "%OUT%" mkdir "%OUT%"

set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
"%VSWHERE%" -latest -products * -property installationPath > "%OUT%\vs.txt"
set /p VS=<"%OUT%\vs.txt"
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1

cl /nologo /O2 /std:c++17 /EHsc /fp:strict /Fo"%OUT%\\" /Fe"%OUT%\parity_cpp.exe" "%HERE%parity_cpp.cpp" "%HERE%..\..\godotextension\fbw_core\fbw_core.cpp" >"%OUT%\cl.log" || (type "%OUT%\cl.log" & exit /b 1)

"%UNITY%\NetCoreRuntime\dotnet.exe" "%UNITY%\DotNetSdkRoslyn\csc.dll" -nologo -target:exe -langversion:9 -nostdlib ^
  -r:"%NETRT%\System.Runtime.dll" -r:"%NETRT%\System.Console.dll" -r:"%NETRT%\System.Private.CoreLib.dll" ^
  -out:"%OUT%\parity_cs.dll" "%HERE%ParityCs.cs" "%HERE%..\..\deltaAuxReflexUnity\Assets\DeltaAux\Runtime\Flight\FbwCore.cs" || exit /b 1
> "%OUT%\parity_cs.runtimeconfig.json" echo {"runtimeOptions":{"tfm":"net6.0","framework":{"name":"Microsoft.NETCore.App","version":"6.0.21"}}}

"%OUT%\parity_cpp.exe" > "%OUT%\cpp.csv" || exit /b 1
"%UNITY%\NetCoreRuntime\dotnet.exe" "%OUT%\parity_cs.dll" > "%OUT%\cs.csv" || exit /b 1
python "%HERE%compare.py" "%OUT%\cpp.csv" "%OUT%\cs.csv"
