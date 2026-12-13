@echo off
rem OpenDecider decision server (UDP). Settings come from the repo-root .env:
rem   DECISION_BASE_URL (bind host:port), DECISION_MODEL, DECISION_GPU, DECISION_CPUS
rem Extra flags are passed through, e.g.  start_server.bat --gpu cpu
cd /d "%~dp0"
start "OpenDecider decision server" /high "%~dp0..\.venv\Scripts\python.exe" server.py %*
