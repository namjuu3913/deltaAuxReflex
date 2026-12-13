@echo off
rem OpenBCI -> deltaAuxReflex 브리지 (UDP 5005, 게임 BCIReceiver)
rem   사용:  start_openbci.bat COM3              (Cyton, 저장된 보정 사용)
rem          start_openbci.bat COM3 calibrate    (60초 안정 기준 측정 후 스트리밍)
rem   다른 보드/옵션은 직접:  .venv\Scripts\python.exe openbci_bridge.py --help
cd /d "%~dp0"
if "%~1"=="" (
    echo Usage: start_openbci.bat COM3 [calibrate]
    echo   Find the dongle COM port in Device Manager - Ports ^(COM ^& LPT^) - "USB Serial Port"
    pause
    exit /b 1
)
set EXTRA=
if /i "%~2"=="calibrate" set EXTRA=--calibrate 60
start "OpenBCI bridge" "%~dp0.venv\Scripts\python.exe" openbci_bridge.py --board cyton --serial-port %1 --record %EXTRA%
