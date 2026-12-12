# Google Play Release Guide — SimpleCal by MKD (Trusted Web Activity / TWA)

This guide walks through publishing the live **SimpleCal - Calorie Counter & Nutrition Tracker by MKD** Blazor WebAssembly PWA to **Google Play** as a **Trusted Web Activity (TWA)**, while preserving a seamless in-place upgrade path to **.NET MAUI Blazor Hybrid** later.

---

## 1. Deploy to Your Final Custom Domain First

> **Important:** A TWA is bound to your domain via `https://simplecal.mattkaydev.com/.well-known/assetlinks.json`. Put the PWA on your final custom domain before generating the Play Store `.aab`.

1. Point your custom domain to static hosting (Cloudflare Pages, GitHub Pages Custom Domain, Netlify, or Hostinger).
2. In **Supabase → Authentication → URL Configuration**, update:
   - **Site URL:** `https://simplecal.mattkaydev.com/`
   - **Redirect URLs:** `https://simplecal.mattkaydev.com/**`
3. Verify these URLs load cleanly in a browser:
   - `https://simplecal.mattkaydev.com/` *(public landing & sign-in web page)*
   - `https://simplecal.mattkaydev.com/app` *(the TWA & installed PWA `start_url` — opens straight into the diary with local Guest Mode)*
   - `https://simplecal.mattkaydev.com/manifest.webmanifest`
   - `https://simplecal.mattkaydev.com/privacy.html`
   - `https://simplecal.mattkaydev.com/delete-account.html`
   - `https://simplecal.mattkaydev.com/.well-known/assetlinks.json`

---

## 2. Generate the Signed Android App Bundle (`.aab`)

### Option A: PWABuilder (Fastest, Web UI)
1. Go to [pwabuilder.com](https://www.pwabuilder.com/) and enter `https://simplecal.mattkaydev.com/`.
2. Verify the manifest & service worker checks pass.
3. Click **Package for Stores → Android → Generate Package**.
4. Choose a **permanent Package ID** (e.g., `com.mkd.simplecal`) — **save this ID and your signing keystore safely**, because reusing the same Package ID + signing key lets you replace the TWA with `.NET MAUI Blazor Hybrid` later as a normal Play Store update without losing users or ratings.
5. Download the generated `.aab` and `assetlinks.json`.

### Option B: Bubblewrap CLI
```bash
npm install -g @bubblewrap/cli
bubblewrap init --manifest=https://simplecal.mattkaydev.com/manifest.webmanifest
bubblewrap build
```

---

## 3. Update Digital Asset Links (`assetlinks.json`)

So Chrome hides the browser address bar and launches the TWA in full-screen native mode:

1. Upload your `.aab` to **Google Play Console** (Internal Testing or Closed Testing track).
2. In **Play Console → Setup → App Signing**, copy the **App signing key certificate → SHA-256 certificate fingerprint**.
3. Update `src/CalorieTracker.Web/wwwroot/.well-known/assetlinks.json` with:
   - Your real `package_name`
   - Your Play App Signing SHA-256 fingerprint (and optionally your upload key fingerprint for local testing).
4. Commit, push, and verify `https://simplecal.mattkaydev.com/.well-known/assetlinks.json` returns valid JSON (`Content-Type: application/json`).

---

## 4. Google Play Console Store Checklist

- **Privacy Policy URL:** `https://simplecal.mattkaydev.com/privacy.html`
- **Account Deletion URL:** `https://simplecal.mattkaydev.com/delete-account.html`
- **Health Apps Declaration:** Select **Nutrition** and **Activity & Fitness** (the app includes a "general wellness / not medical advice" disclaimer in Terms & Privacy Policy).
- **Data Safety Form:**
  - Local SQLite data stays on-device.
  - Optional account sign-in collects Email + synced diary/body metrics (encrypted in transit, user-deletable in-app).
  - Camera permission is used only on-device for barcode scanning (not collected or shared).
- **Monetization for v1:** Ship the initial TWA **100% free** with no external checkout links inside the Android app to avoid Google Play Billing policy issues.
- **Closed Testing (if required):** Personal Play Console accounts created after Nov 2023 require 12 opted-in testers for 14 continuous days before Production release.
