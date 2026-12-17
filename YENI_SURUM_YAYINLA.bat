@echo off
chcp 65001 >nul
title FSMVÜ Mevzuat Asistanı — GitHub'da Yeni Sürüm Yayınla
echo ========================================================================
echo   FSMVÜ Öğrenci İşleri — Tek Tıkla GitHub Sürüm Yayınlayıcı
echo   (Derler, Test Eder, Setup EXE + SHA-256 update.json Uretir ve Yukler)
echo ========================================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0desktop_app\installer\publish_release.ps1" %*
if errorlevel 1 (
    echo.
    echo [HATA] Yayinlama tamamlanamadi. Yukaridaki mesaji kontrol edin.
    pause
    exit /b 1
)
echo.
pause
