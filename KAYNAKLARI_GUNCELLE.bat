@echo off
chcp 65001 >nul
title FSMVU Ogrenci Isleri — Resmi Kaynaklari Guncelle
cd /d "%~dp0"

echo.
echo ====================================================================
echo   FSMVU Ogrenci Isleri Direktorlugu — Resmi Kaynak Guncelleyici
echo   Yonetmelikler, Yonergeler, Usul-Esaslar, Kilavuzlar ve 2026-2027
echo   Akademik Takvimi resmi FSMVU ve Mevzuat kaynaklarindan guncelleniyor.
echo ====================================================================
echo.

where uv >nul 2>nul
if %errorlevel%==0 (
    echo [Bilgi] uv bulundu — PDF tam metin indeksleme ile guncelleme baslatiliyor...
    uv run --with pypdf python scripts\download_and_prepare_sources.py
    goto :finish
)

where python >nul 2>nul
if %errorlevel%==0 (
    echo [Bilgi] Python bulundu — guncelleme baslatiliyor...
    python scripts\download_and_prepare_sources.py
    goto :finish
)

where py >nul 2>nul
if %errorlevel%==0 (
    echo [Bilgi] Python Launcher bulundu — guncelleme baslatiliyor...
    py -3 scripts\download_and_prepare_sources.py
    goto :finish
)

echo [HATA] Bilgisayarda Python veya uv bulunamadi.
echo Guncelleme icin Python 3.10+ kurulu olmalidir.
echo (Mevcut indirilen belgelerle PORTALI_AC.bat yine de cevrimdisi calisir.)
echo.
pause
exit /b 1

:finish
echo.
if %errorlevel%==0 (
    echo ====================================================================
    echo   [BASARILI] Tum resmi belgeler, NotebookLM yukleme paketi
    echo   (03_NotebookLM_Yuklemeye_Hazir\), 2026-2027 takvim JSON verisi
    echo   ve web portali arama indeksi guncellendi!
    echo ====================================================================
) else (
    echo [UYARI] Guncelleme sirasinda bazi hatalar olustu. Internet baglantinizi
    echo kontrol edip tekrar deneyebilirsiniz.
)
echo.
pause
exit /b %errorlevel%
