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

Betik paketi geçici bir klasörde kurar, `smoke.mjs` ile çalışan Talvora'ya bağlanıp araç listesini ve bir okuma aracını dener ve `artifacts/claude-desktop-kopru/talvora-chat-<sürüm>.mcpb` dosyasını üretir. Deneme kırmızıysa dosya üretilmez. `-Install` ile kurulu eklentiyi `%LOCALAPPDATA%\Talvora\claude-desktop-kopru-yedek` altına `.mcpb` olarak yedekler (son üç yedek tutulur) ve yeni dosyayı Claude Desktop'a verir. Claude Desktop'un açtığı pencerede "Yükle" (Install) seçilir, sonra Claude Desktop yeniden başlatılır. Pencere açılmazsa dosya Ayarlar › Uzantılar (Settings › Extensions) › Gelişmiş ayarlar › "Uzantı yükle…" (Install Extension…) ile seçilir. `-Install` olmadan yalnızca dosya üretilir.

Kurulumdan sonra iki şey doğrulanır: `%LOCALAPPDATA%\Claude-Data\<profil>\extensions-installations.json` içinde `local.mcpb.taylan-soylu.talvora-chat-local` sürümü yeni sürüm olmalı ve yeni bir Claude Desktop sohbeti Talvora araçlarını (örneğin `talvora_path_info`) çalıştırabilmeli.

`mcp-remote` güncellemesi: `package.json` içindeki sürümü değiştirip bu klasörde `pnpm install --lockfile-only` çalıştırın, `manifest.json` ve `package.json` sürümünü birlikte yükseltin, sonra betiği `-Install` ile çalıştırın.

## Geri alma

Yedek klasöründeki en yeni `.mcpb` dosyasını Claude Desktop'ta açın (Ayarlar › Uzantılar › "Uzantı yükle…", Settings › Extensions › Install Extension…) ve Claude Desktop'u yeniden başlatın.
