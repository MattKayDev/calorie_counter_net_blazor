# Calorie Tracker (Blazor WebAssembly PWA)

A free, local-first, mobile-friendly calorie, nutrient, and body-metrics tracker built with **.NET 10 Blazor WebAssembly (PWA)** and **local SQLite**.

**Live App (GitHub Pages):** https://mattkaydev.github.io/calorie_counter_net_blazor/

## Screenshots

### Calorie Diary
<img src="docs/screenshots/diary.png" alt="Calorie Diary" width="360" />

### Body & Progress
<img src="docs/screenshots/progress.png" alt="Body & Progress" width="360" />

### Settings
<img src="docs/screenshots/settings.png" alt="Settings" width="360" />

### Dark Mode & Themes
<img src="docs/screenshots/appearance-dark.png" alt="Dark Mode & Themes" width="360" />

## Features
- **Daily Calorie & Nutrient Diary:** Track calories, protein, carbs, fat, saturated fat, sugars, fibre, and salt with **Standard**, **Compact** (collapsible nutrients), or **Minimal** summary styles, a **Fixed / Scrollable** summary toggle, **Quick Calories** logging (raw kcal with optional label), serving counts displayed on every logged item, **Edit & Duplicate** across meal times and dates (with servings multiplier), **Single-Meal Copy**, and 1-tap **Copy Yesterday**.
- **Full History Calendar:** Jump to any past day or month to review daily calorie totals and logged foods.
- **Custom Meal Times & Optional Water Tracker:** Start with Breakfast, Lunch, Dinner, and Snacks — add, edit (with a flat icon picker), reorder, or archive meal slots, plus an optional, reorderable daily **Water Tracker** (`-250`, `+250ml`, `+500` quick buttons).
- **Local-First Hybrid Food Search, Barcode Scanner & Food Library:**
  - Live camera barcode scanning (with manual barcode entry fallback).
  - 3-tier lookup: **Local `foods.sqlite` → Shared Supabase Cloud Catalog → Open Food Facts + USDA**, caching results locally for offline use and (when signed in) syncing private custom foods across devices.
  - Remembers recent custom portions per food, supports **`g` / `ml`** units, includes a **Servings** multiplier (`1x`, `2x`, or custom) when logging or editing, lets you create and edit custom foods without duplication, and organizes foods under **All Foods**, **Custom**, and **Meals** tabs.
- **Optional Cloud Account, Cross-Device Sync & Offline Mode:**
  - **Guest (No Account):** 100% free local-only forever with zero sign-up wall.
  - **Free Account:** Optional Email + Password / 6-digit OTP sign-in with automatic cross-device sync (including auto-sync on app resume & reconnect) for settings, goals, meal times, custom foods, saved meals, and a rolling 14-day cloud history (older local data is never deleted). Includes **First-Login Merge**, **Forgot / Change Password**, self-service **Delete Account**, live sync status badges, and an **Offline** banner when disconnected.
- **Food/Meal Sharing & Read-Only Shared Diaries:**
  - Share any custom food or saved meal via short share codes (`FOOD-...` / `MEAL-...`) or clickable deep links (`?import=...`) that anyone can preview and import.
  - Share read-only access to your Diary (and optionally Body Metrics) with a partner or coach via revocable invite codes (`DIARY-...`) or clickable links (`?invite=...`) enforced by Postgres Row Level Security.
- **Body Metrics, BMI, Body Fat % & Goal Weight Forecast:**
  - Track weight, height, and tape measurements (neck, waist, hip) with automatic **BMI** and **US Navy Body Fat %** calculations (plus optional manual smart-scale Body Fat % entry).
  - Smooth **Weight Goal** onboarding with live recommended daily calories and goal date projections as you type, plus **14D / 30D / 90D / All** weight trend and calorie charts with period averages.
- **Appearance, Organized Settings, Onboarding & Reminders:** Light & Dark mode, **8 accent colour schemes**, Metric / UK Imperial / US Imperial unit switching, skippable 3-step **First-Run Onboarding**, **Daily Logging Reminders** (Web Push ready for iOS 16.4+ Home Screen PWAs & modern browsers), a dismissible **Install on iPhone** banner, in-app **Privacy Policy & Terms of Service**, a grouped **Profile** submenu, and built-in **Report a Problem** with automatic diagnostic error attachment.
- **Privacy-First Split SQLite Storage & CSV Export:**
  - `personal.sqlite` keeps all diary logs, body measurements, water logs, saved meals, and goals strictly private on-device.
  - `foods.sqlite` stores only the shareable food catalog with zero personal data.
  - Live database storage sizes, 1-click `.sqlite` backup/restore, and **CSV exports** for Diary & Body Metrics in **Settings → Backups**.
- **PWA Updates & Versioning:** Automatic **"Update ready"** in-app notifications plus **Settings → Updates** showing the current 4-part version (`v0.5.0.0`) and 1-tap update & reload.

## Architecture
- `src/CalorieTracker.Domain` — Pure C# models, repository interfaces, unit conversions, BMI / Body Fat % / Goal Weight math.
- `src/CalorieTracker.Data.Sqlite` — Split SQLite repositories (`personal.sqlite` & `foods.sqlite`) behind `IPersonalSqliteEngine` / `IFoodsSqliteEngine`.
- `src/CalorieTracker.Services` — Open Food Facts + USDA FoodData Central client, local-first `FoodLookupService`, `DiaryService`, and platform interfaces.
- `src/CalorieTracker.UI` — Shared Razor Class Library (ready to reuse in a future **.NET MAUI Blazor Hybrid** native mobile app).
- `src/CalorieTracker.Web` — Thin Blazor WebAssembly PWA host (`sql.js` + IndexedDB persistence, `html5-qrcode` camera scanner, `.htaccess` for Hostinger, GitHub Pages CI workflow).
- `tests/CalorieTracker.Tests` — Unit & in-memory SQLite integration tests.

## Running Locally
```bash
dotnet run --project src/CalorieTracker.Web
```
Or with live reload:
```bash
dotnet watch --project src/CalorieTracker.Web
```

## Running Tests
```bash
dotnet test
```

## Deploying to Static Hosting (Hostinger / GitHub Pages)
- **GitHub Pages:** Automatically built, tested, and deployed on every push to `main` via `.github/workflows/deploy-pages.yml`.
- **Hostinger / Static Web Host:**
  ```bash
  dotnet publish src/CalorieTracker.Web -c Release -o publish
  ```
  Upload the contents of `publish/wwwroot/` (including `.htaccess`) to `public_html`.
