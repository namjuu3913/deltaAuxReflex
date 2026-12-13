@echo off
rem Passive BCI (ESP32 + ADS1299, OpenBCI WiFi protocol)
rem   start_bci.bat           : pipeline (real board) + GUI
rem   start_bci.bat mock      : pipeline (virtual signal) + GUI
rem   start_bci.bat nogui     : pipeline only
rem Close the OpenBCI GUI first - the ESP32 accepts only one TCP client.
rem Closing the GUI window does not stop the pipeline (Ctrl+C in its console window does).
cd /d "%~dp0"
set ARGS=
if /i "%~1"=="mock" set ARGS=--source mock
start "Passive BCI pipeline" "%~dp0.venv\Scripts\python.exe" run_pipeline.py %ARGS%
if /i "%~1"=="nogui" exit /b 0
start "" "%~dp0.venv\Scripts\pythonw.exe" run_gui.py
