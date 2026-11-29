@echo off
rem Builds the MSI (installer\build-installer.ps1), closes Nib gracefully so it autosaves, installs the new build over
rem the old one (per-user, no admin; notebooks in %%LOCALAPPDATA%%\Nib are never touched) and relaunches it.
rem Full output: artifacts\build-log.txt   Result: artifacts\build-status.txt
setlocal
rem msiexec rejects paths containing ".." (error 1324), so resolve the repo root to a clean absolute path.
for %%I in ("%~dp0..") do set "ROOT=%%~fI"
if not exist "%ROOT%\artifacts" mkdir "%ROOT%\artifacts"
set LOG=%ROOT%\artifacts\build-log.txt
set STATUS=%ROOT%\artifacts\build-status.txt
echo RUNNING> "%STATUS%"
echo [%date% %time%] Building installer... > "%LOG%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-installer.ps1" >> "%LOG%" 2>&1
if errorlevel 1 (echo BUILD_FAILED> "%STATUS%" & echo Build failed, see %LOG% & exit /b 1)
set MSI=
for /f "delims=" %%F in ('dir /b /o-d "%ROOT%\artifacts\Nib-*-x64.msi"') do if not defined MSI set MSI=%ROOT%\artifacts\%%F
echo [%date% %time%] Built %MSI% >> "%LOG%"
taskkill /IM Nib.exe >> "%LOG%" 2>&1
timeout /t 4 /nobreak > nul
echo [%date% %time%] Installing... >> "%LOG%"
msiexec /i "%MSI%" /passive /norestart /l*v "%ROOT%\artifacts\install-log.txt"
if errorlevel 1 (echo INSTALL_FAILED> "%STATUS%" & echo Install failed, see artifacts\install-log.txt & exit /b 1)
echo [%date% %time%] Installed. >> "%LOG%"
start "" "%LOCALAPPDATA%\Programs\Nib\Nib.exe"
echo OK %MSI%> "%STATUS%"
endlocal
