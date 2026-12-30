# MissionPlanner-Avalonia Yol Haritası (Roadmap)

Bu belge, Aralık 2026 kapsamlı denetimi (backend uyumluluğu, kasma/performans, güvenlik, platformlar arası uyumluluk ve UI/UX) sonrasında tamamlanan sertleştirmelerin ardından kalan yapısal iyileştirmeleri ve yeni özellik önceliklerini sıraya koyar.

---

## Faz A — Kısa Vade: Altyapı Temizliği & Donanım Doğrulaması (Öncelik: Yüksek)

1. **Gerçek Donanım (Cube Black / Pixhawk) & CI Doğrulaması** *(Bekliyor — PR & donanım testi)*
   - `fix/audit-hardening` dalını `main`'e PR olarak açıp GitHub Actions matrisinde (`win-x64`, `linux-x64`, `osx-arm64`, `osx-x64`) derleme + test doğrulaması almak.
   - Gerçek Cube Black üzerinde USB bağlama/çıkarma, parametre indirme (MAVFTP + fallback), HUD/Harita kararlılığı, Accel/Compass kalibrasyonu ve arm'lı bağlantı kesme uyarısını doğrulamak.
2. **`ConfigPlannerView` Ayarlarının Canlı Bağlanması** *(Tamamlandı)*
   - `NUM_tracklength`, `CHK_maprotation`, `CHK_hudshow`, `hudcolor`, `CHK_resetapmonconnect`, `CHK_rtsresetesp32`, `loadwpsonconnect`, `Params_BG`, `displayview` (Basic/Advanced), `SlowMachine`, `CHK_disttohomeflightdata`, `mapicondesc`, `speechenable` canlı geçişi, eksik sesli uyarılar ve kanonik `MAVLink_gcssysid` bağlandı.
   - WinForms'a özgü `CHK_GDIPlus` kaldırıldı; harici akış gerektiren port edilmemiş seçenekler (`Show Airports`, `Show TFR`, `Enable ADSB`, `Password Protect`, `Secondary Style`, `Map Cache`, `Beta Updates`) kullanıcıyı yanıltmamak için pasifleştirildi.
3. **Arka Plan `DispatcherTimer` & Yaşam Döngüsü Optimizasyonu** *(Tamamlandı)*
   - `BackstageViewModel` altındaki tüm timer kullanan sayfalar (12 sayfa + `ConfigParamLoadingViewModel`) `IBackstageLifecycle` ile yalnızca aktif sekme ve aktif sayfadayken çalışır hâle getirildi.
   - `SetupViewModel` ve `ConfigViewModel` arasında çift oluşturulan `ConfigParamLoadingViewModel` tekilleştirildi; `Dialogs.ShowOwned<T>` ownersız kapanış sonucu ve `LogBrowseView` ağaç seçim güncellemesi düzeltildi.
4. **Harita (`FlightPlannerMap` & `MapView`) Sürükleme & Track Optimizasyonu** *(Tamamlandı)*
   - Waypoint ve grup sürüklemedeki 3×–41× döngüsel yeniden çizim `MoveWaypointsBatch` + 60 Hz (`16 ms`) throttle ile 1×/frame'e indirildi.
   - `MapView` track tamponu `Queue<Coordinate>` halka tamponuna geçirildi ve `NUM_tracklength` ayarına bağlandı.

---

## Faz B — Orta Vade: Cross-Platform Parite ve Gelişmiş Özellikler (Öncelik: Orta)

1. **macOS Apple Silicon (`osx-arm64`) Video Desteği**
   - `osx-arm64` paketlerinden x86_64 `libvlc.dylib` çıkarıldı; Apple Silicon üzerinde yerel `arm64` LibVLC (veya GStreamer/AVFoundation) köprüsünü eklemek.
2. **Multi-Link / Çoklu Araç Desteği (PR #30'dan seçici uyarlama)**
   - Aynı anda birden fazla MAVLink bağlantısı (ör. ana telemetri + ikincil UDP/TCP veya takip aracı) ve araçlar arası hızlı geçiş.
3. **MAVFTP Görev & Parametre Aktarımı İyileştirmeleri**
   - Büyük görev/fence/rally dosyalarının MAVFTP üzerinden hızlı indirme/yükleme desteği.
   - `LogBrowseView` içinde çok büyük `.bin` (100 MB+) dosyaları için artımlı/indeksli okuma ve mesaj tipi değişiminde tablo yenileme.
4. **macOS & Linux Joystick (HID) Desteği**
   - Windows dışındaki platformlarda (macOS IOKit/HID, Linux `/dev/input/js*` veya `evdev`) yerel kumanda/joystick desteği.
5. **Linux Paketleme (`.deb` / AppImage)**
   - `release.yml` içine Linux için `.deb` ve/veya `.AppImage` üretimi + udev/dialout grubu kurulum notları eklemek.

---

## Faz C — Uzun Vade: Upstream Senkronizasyonu ve Test Kapsamı

1. **Upstream `external/MissionPlanner` Submodule Güncellemesi**
   - Submodule'ü güncel ArduPilot/MissionPlanner commit'ine çekip `Directory.Build.targets` uyumluluk yamalarını doğrulamak.
   - `log4net` ve `SixLabors.ImageSharp` gibi transitive CVE uyarılarını upstream veya merkezi `Directory.Packages.props` üzerinden temizlemek.
2. **Headless Avalonia UI & Mock MAVLink Entegrasyon Testleri**
   - `Avalonia.Headless.XUnit` ile kritik ekranların (FlightData, FlightPlanner, ConfigRadio, InstallFirmware, LogBrowse) sahte MAVLink akışıyla çökme/sızıntı testlerini CI'a eklemek.
3. **Erişilebilirlik, Klavye Kısayolları ve Tema Tutarlılığı**
   - macOS (`Cmd`) ve Windows/Linux (`Ctrl`) kısayollarının tutarlı çalışması, koyu/açık tema kontrast kontrolü ve yüksek DPI ölçekleme doğrulaması.
