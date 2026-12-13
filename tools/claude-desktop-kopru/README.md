# Talvora Chat köprüsü (Claude Desktop eklentisi)

Claude Desktop'taki "Talvora Chat" eklentisinin kaynağı. Eklenti, bilgisayarda çalışan Talvora hizmetine (`http://127.0.0.1:7676/mcp`) yerel bir köprü kurar; dışarıya açık bir uç nokta yoktur. Köprü, `mcp-remote` paketini Claude Desktop'un kendi Node çalışma ortamında süreç başlatmadan çalıştırır ve çağrıları Talvora'ya "Claude" adıyla tanıtır.

## Ne yapar

- Talvora hizmeti henüz açılmadıysa (oturum açılışında olduğu gibi) `/healthz` yanıt verene kadar en çok 20 saniye bekler; böylece köprü Claude Desktop yeniden başlatılana kadar kapalı kalmaz.
- `--no-oauth` ile çalışır: yerel hizmette oturum açma yoktur; bir 401 hata olarak bildirilir, tarayıcı açılmaz.
- Bağımlılık tek ve sabit sürümdedir (`mcp-remote`); `pnpm-lock.yaml` tüm ağacı kilitler, Dependabot haftalık günceller.

## Derleme ve kurulum

```powershell
pwsh -NoProfile -File scripts/Build-ClaudeDesktopBridge.ps1 -Install
```

Betik paketi geçici bir klasörde kurar, `smoke.mjs` ile çalışan Talvora'ya bağlanıp araç listesini ve bir okuma aracını dener ve `artifacts/claude-desktop-kopru/talvora-chat-<sürüm>.mcpb` dosyasını üretir. Deneme kırmızıysa dosya üretilmez. `-Install` ile kurulu eklentiyi `%LOCALAPPDATA%\Talvora\claude-desktop-kopru-yedek` altına `.mcpb` olarak yedekler (son üç yedek tutulur), yeni paketi kurulu eklenti klasörüne yerleştirir ve denemeyi orada bir kez daha çalıştırır. Deneme kırmızıysa yedek geri konur. Kimsenin bir pencereye tıklaması gerekmez. Claude Desktop 19, eklentinin sürümünü ve manifestini klasördeki `manifest.json` dosyasından okur ve içerik özetini denetlemez. Bu yüzden `extensions-installations.json` içindeki eski sürüm ve özet alanları güncellenmez ve dikkate alınmamalıdır. Doğru sürüm, eklenti klasöründeki `manifest.json` dosyasında yazandır. Yeni köprü, Claude Desktop'un bir sonraki açılışında yüklenir. Yedekten geri koyma adımı yeniden denenmez. Betik ayna kopyalama sırasında durdurulursa klasör yarım kalır; o durumda betik yeniden çalıştırılır. `-Install` olmadan yalnızca dosya üretilir.

İlk kurulum Claude Desktop üzerinden yapılır: Ayarlar › Uzantılar (Settings › Extensions) › "Uzantı yükle…" (Install Extension…) ile `.mcpb` dosyası seçilir. Kurulumdan sonra yeni bir Claude Desktop sohbeti Talvora araçlarını (örneğin `talvora_path_info`) çalıştırabilmeli.

`mcp-remote` güncellemesi: `package.json` içindeki sürümü değiştirip bu klasörde `pnpm install --lockfile-only` çalıştırın, `manifest.json` ve `package.json` sürümünü birlikte yükseltin, sonra betiği `-Install` ile çalıştırın.

## Geri alma

Yedek klasöründeki en yeni `.mcpb` dosyasını bir klasöre açın, `robocopy <açılan klasör> <eklenti klasörü> /MIR` ile eklenti klasörüne yerleştirin ve Claude Desktop'u yeniden başlatın. Aynı dosya Ayarlar › Uzantılar › "Uzantı yükle…" (Settings › Extensions › Install Extension…) ile de kurulabilir.
