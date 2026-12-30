# MissionPlanner-Avalonia Yol Haritası & Oturum Devir Durumu (`ROADMAP.md`)

> **Mevcut Dal:** `fix/audit-hardening` (`main` üzerine 20 atomik commit; henüz push/PR açılmadı)
> **Test Durumu:** `100 / 100` geçti (`Release`, `dotnet format whitespace` temiz) — Mock Cube Black MAVLink v2 E2E + gerçek `flight.tlog` (5.6 MB) / `log171.bin` (2.8 MB) replay + canlı resmi **ArduPlane** & **ArduCopter** SITL doğrulandı.

---

## Tamamlanan Fazlar (Özet)

| Faz | Durum | Öne Çıkanlar |
|---|---|---|
| **Çekirdek Stabilizasyon & Güvenlik** | Tamamlandı | Cube Black `cs.messages`/Map/`NaN`/USB kopma crash'leri, thread-safe `Settings` + `AppPaths`, Lua/MAVFTP/Speech/Updater/SITL/CI sertleştirmesi, Avalonia `11.3.18` hizalaması |
| **Faz A — Altyapı, Ayarlar & Performans** | Tamamlandı | `ConfigPlannerView` canlı ayarları, 12 Backstage sayfası `IBackstageLifecycle` + tekil `ParamLoading`, talep bazlı HUD easing + 512 girişli `FormattedText` önbelleği, `FlightPlannerMap` 41×→1× sürükleme throttle, `MapView` halka tampon, tüm UI-blokaj MAVLink komutlarının arka plana alınması |
| **Uçuş Güvenliği & Katman 1–3 Doğrulama** | Tamamlandı | WP0 Home + `mav_mission` (`MISSION_INT`) görev yükle/oku/doğrula, `Feet`/hız birim + `InvariantCulture` + `.waypoints` frame koruması, dinamik ArduPlane/QuadPlane/Copter modları, `Engine_Stop`/havada `Disarm`/`TakeOffHere` onayları, HUD `NO HEARTBEAT` uyarısı, `CubeOrange`/`CubeOrangePlus` firmware varyant filtresi; gerçek log + canlı ArduPlane/ArduCopter SITL testleri |

---

## Yeni Oturumda Sıradaki İşler

| Faz | Öncelik | Konu | Kapsam / Hedef |
|---|---|---|---|
| **Sıradaki Adım** | Yüksek | **CI Matrisi & PR (`fix/audit-hardening` → `main`)** | Dalı pushlayıp `win-x64` / `linux-x64` / `osx-arm64` / `osx-x64` GitHub Actions matrisinde derleme + 100 test doğrulaması almak; PR #30'a (`Rouniy`) nazik durum notu yazmak |
| **Katman 4** | Yüksek | **Gerçek Donanım Bench Testi (Pervanesiz)** | Fiziksel **Cube Orange / Orange+** veya **Cube Black** üzerinde [SITL-TESTING.md](../SITL-TESTING.md) Bölüm D kontrol listesini (çift USB port MAVLink+SLCAN, canlı ADS-B, 3 IMU/pusula, kablo çekme, görev yükle/oku, mod geçişi) yürütmek |
| **Faz B** | Orta | **macOS Apple Silicon (`osx-arm64`) Video** | Çıkarılan x86_64 `libvlc.dylib` yerine yerel `arm64` LibVLC (veya GStreamer/AVFoundation) video köprüsü |
| **Faz B** | Orta | **Multi-Link / Çoklu Araç (PR #30'dan seçici)** | Eşzamanlı birden fazla MAVLink bağlantısı (ana telemetri + ikincil UDP/TCP) ve araçlar arası geçiş |
| **Faz B** | Orta | **Büyük `.bin` Log & MAVFTP İyileştirmeleri** | 100 MB+ `.bin` dosyalarında indeksli/artımlı okuma, `DataTable.Compute` yerine hafif ifade ayrıştırıcı, MAVFTP görev aktarımı |
| **Faz B** | Orta | **macOS & Linux HID Joystick** | Windows dışında macOS (IOKit/HID) ve Linux (`/dev/input/js*` veya `evdev`) yerel kumanda desteği |
| **Faz B** | Orta | **Linux Paketleme** | `release.yml`'ye `.deb` / `.AppImage` üretimi + `dialout`/udev kurulum notları |
| **Faz C** | Normal | **Upstream Submodule & CVE Temizliği** | `external/MissionPlanner` submodule'ünün güncel ArduPilot commit'ine çekilmesi, `log4net` / `SixLabors.ImageSharp` transitive CVE uyarılarının temizlenmesi |
| **Faz C** | Normal | **Kısayol, Tema & DPI Tutarlılığı** | macOS (`Cmd`) / Windows-Linux (`Ctrl`) kısayol hizalaması, koyu/açık tema kontrastı ve yüksek DPI doğrulaması |
