@echo off
rem ============================================================
rem  deltaAuxReflex - start the local services, then press Play in Unity
rem    1) Decision server (OpenDecider / NIL)  : DECISION_BASE_URL  (default udp://127.0.0.1:4300)
rem    2) Edge bridge (STT -> LLM -> TTS)      : EDGE_WS_URL        (default ws://127.0.0.1:8765)
rem    3) Gaze tracker (optional)              : UDP 4242           -> start_all.bat gaze
rem  Endpoints and feature switches come from .env (copy .env.example).
rem  The decision server is skipped when ENABLE_DECISION=false.
rem  The LLM / STT / TTS servers are yours (BYO-Backend) and are not started here.
rem  Each Python component uses its own virtualenv: <component>\.venv (see README).
rem ============================================================
setlocal EnableDelayedExpansion
set ROOT=%~dp0

if not exist "%ROOT%.env" (
    echo [!] .env not found - copy .env.example to .env and fill in your endpoints.
)

set ENABLE_DECISION_VALUE=true
if exist "%ROOT%.env" (
    for /f "usebackq tokens=1,* delims==" %%A in ("%ROOT%.env") do (
        if /i "%%A"=="ENABLE_DECISION" for /f "tokens=1" %%V in ("%%B") do set ENABLE_DECISION_VALUE=%%V
    )
)
if defined ENABLE_DECISION set ENABLE_DECISION_VALUE=%ENABLE_DECISION%

if /i "!ENABLE_DECISION_VALUE!"=="false" (
    echo [1/3] Decision server skipped ^(ENABLE_DECISION=false^)
) else (
    echo [1/3] Decision server ^(OpenDecider^) ...
    start "Decision server" /high "%ROOT%OpenDecider\.venv\Scripts\python.exe" "%ROOT%OpenDecider\flight_server\server.py"
)

echo [2/3] Edge bridge ...
start "Edge bridge" "%ROOT%edge_bridge\.venv\Scripts\python.exe" "%ROOT%edge_bridge\bridge.py"

if /i "%~1"=="gaze" (
    echo [3/3] Gaze tracker ^(calibration window opens fullscreen^) ...
    start "Gaze tracker" /high "%ROOT%Backend_python\.venv\Scripts\python.exe" "%ROOT%Backend_python\eyetracker\gaze_tracker_v6_headfree.py"
) else (
    echo [3/3] Gaze tracker skipped ^(start_all.bat gaze to include it^)
)
echo Open deltaAuxReflexUnity in Unity and press Play.
endlocal
