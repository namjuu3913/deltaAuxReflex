@echo off
rem OpenBCI -> deltaAuxReflex bridge (UDP 5005, game BCIReceiver)
rem   Usage: start_openbci.bat COM3              (Cyton, uses the saved calibration)
rem          start_openbci.bat COM3 calibrate    (60 s resting baseline, then streaming)
rem   Other boards/options directly:  .venv\Scripts\python.exe openbci_bridge.py --help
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
