@echo off
chcp 65001 >nul
title FSMVÜ Mevzuat Asistanı — Tek Parça Kurulum (Setup EXE) Oluşturucu
echo ========================================================================
echo   FSMVÜ Öğrenci İşleri — Mevzuat Asistanı Tek Parça Setup EXE Derleyici
echo ========================================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0desktop_app\installer\build_installer.ps1" %*
if errorlevel 1 (
    echo.
    echo [HATA] Kurulum paketi olusturulurken bir sorun olustu.
    pause
    exit /b 1
)
echo.
echo [TAMAM] Kurulum_Paketi klasorundeki Setup EXE dagitima hazirdir!
pause
