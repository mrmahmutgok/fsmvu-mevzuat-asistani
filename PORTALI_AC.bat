@echo off
chcp 65001 >nul
title FSMVU Ogrenci Isleri — Mevzuat ve Prosedur Bilgi Portali
set "PORTAL_FILE=%~dp0portal\index.html"

if not exist "%PORTAL_FILE%" (
    echo.
    echo [HATA] Portal dosyasi bulunamadi: %PORTAL_FILE%
    echo Lutfen once KAYNAKLARI_GUNCELLE.bat dosyasini calistirin.
    echo.
    pause
    exit /b 1
)

echo.
echo ====================================================================
echo   FSMVU Ogrenci Isleri Direktorlugu — Mevzuat ve Prosedur Portali
echo   Portal varsayilan tarayicinizda aciliyor (0 TL, cevrimdisi hazir)...
echo ====================================================================
echo.
start "" "%PORTAL_FILE%"
timeout /t 2 /nobreak >nul
exit /b 0
