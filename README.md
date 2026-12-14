<div align="center">
  <a href="https://jellyfin.org/">
    <img src="https://img.shields.io/badge/Jellyfin_10.11.x-Supported-00A4DC?style=flat&labelColor=transparent&logo=jellyfin&logoColor=00A4DC" alt="Jellyfin 10.11.x supported">
  </a>
  &nbsp;
  <a href="https://jellyfin.org/">
    <img src="https://img.shields.io/badge/Jellyfin_12.x.x-Supported-00A4DC?style=flat&labelColor=transparent&logo=jellyfin&logoColor=00A4DC" alt="Jellyfin 12.x.x supported">
  </a>
</div>

<div align="center">
  <img src="assets/jellyframe.png" alt="Jellyframe Logo" width="360" />
  <h1>Jellyframe</h1>
  <p>A complete customization and extension framework for Jellyfin. Install community mods and themes from the dashboard, or build your own with a full server-side JavaScript/Typescript/Python/C#/Go/Rust API Surface. As of 1.5.7, includes generative features for creating or updating mods/themes/addons, so now you can bring any idea to life without lifting a finger.</p>
</div>

<p align="center">
  <a href="https://github.com/Jellyfin-PG/JellyFrame/actions/workflows/ci.yml">
    <img src="https://github.com/Jellyfin-PG/JellyFrame/actions/workflows/ci.yml/badge.svg" alt="CI Status" />
  </a>
  <a href="https://github.com/Jellyfin-PG/JellyFrame/actions/workflows/codeql.yml">
    <img src="https://github.com/Jellyfin-PG/JellyFrame/actions/workflows/codeql.yml/badge.svg" alt="CodeQL Status" />
  </a>
  <a href="https://github.com/Jellyfin-PG/JellyFrame/releases/latest">
    <img src="https://img.shields.io/github/v/release/Jellyfin-PG/JellyFrame?logo=github&color=blue" alt="Latest Release" />
  </a>
  <a href="https://github.com/Jellyfin-PG/JellyFrame/releases">
    <img src="https://img.shields.io/github/downloads/Jellyfin-PG/JellyFrame/total?label=downloads" alt="Total Downloads" />
  </a>
</p>

---

## Screenshots

<p align="center">
  <a href="assets/screen01.png">
    <img src="assets/screen01.png" width="45%" alt="Jellyframe Mod Marketplace" />
  </a>
   
  <a href="assets/screen02.png">
    <img src="assets/screen02.png" width="45%" alt="Jellyframe Live Editor" />
  </a>

  <a href="assets/screen03.png">
    <img src="assets/screen03.png" width="45%" alt="Jellyframe Variables" />
  </a>
</p>
<p align="center">
  <em>Click on an image to view it full size.</em>
</p>

---

## Installation

JellyFrame depends on the **File Transformation** plugin to inject CSS and JavaScript into Jellyfin's web interface. Both plugins must be installed from the same plugin catalogue — install them in the order below.

### Step 1 — Add the plugin catalogue

1. Open your Jellyfin dashboard
2. Go to **Administration → Plugins → Repositories**
3. Click **Add** and enter the following URL:

```
https://raw.githubusercontent.com/Jellyfin-PG/Repository/refs/heads/main/manifest.json
```

4. Click **Save**

### Step 2 — Install File Transformation

1. Go to **Administration → Plugins → Catalogue**
2. Find **File Transformation** and click **Install**
3. When prompted, confirm the installation

### Step 3 — Install JellyFrame

1. Still in the **Catalogue**, find **JellyFrame** and click **Install**
2. When prompted, confirm the installation

### Step 4 — Restart Jellyfin

Restart your Jellyfin server. Both plugins must be active at the same time — File Transformation handles the page injection, JellyFrame manages your mods and themes.

### Step 5 — Confirm installation

After restarting, open your Jellyfin dashboard. You should see the JellyFrame entries in the left-hand menu:

- **Mods** — install frontend (`css`, `js`, `ts`, `wasm`) and backend (`serverjs`, `serverts`, `servercs`, `serverpy`, `serverrust`, `servergo`, `serverwasm`) mods
- **Themes** — install and customize themes
- **Automations** — build visual Trigger → Condition → Action rules or write JavaScript, TypeScript, or Python automations with run history and **Scheduled Tasks** integration

---

## Getting started

### Installing a mod

1. Go to **Dashboard → Mods → Marketplace**
2. Enter a `mods.json` repository URL and click **Load Mods**
3. Enable the mods you want — mods with configurable options will show a settings dialog
4. Click **Save & Apply**
5. Hard-refresh your Jellyfin tab with **Ctrl+Shift+R**

### Installing a theme

1. Go to **Dashboard → Themes → Marketplace**
2. Enter a `themes.json` repository URL and click **Load Themes**
3. Click **Apply** on a theme — themes with variables or optional addons will show a configuration dialog
4. Click **Save & Apply**
5. Hard-refresh your Jellyfin tab with **Ctrl+Shift+R**

Only one theme can be active at a time. Themes and mods stack — your active theme loads first, then mods inject on top.

---

## Troubleshooting

**The Mods or Themes menu entries are not showing**
Make sure both File Transformation and JellyFrame are installed and that Jellyfin has been fully restarted after installing both.

**A mod or theme update is not appearing after saving**
Go to the Settings tab of the relevant page and use the cache purge to force a fresh download, then hard-refresh with Ctrl+Shift+R.

**A server mod is not loading**
Check the Jellyfin log for entries tagged `[JellyFrame]`. Missing permissions or failed dependencies will be logged with a clear explanation.

---

## For creators

Looking to build your own mod or theme? See the [creator documentation](https://github.com/Jellyfin-PG/JellyFrame/wiki).

---

## Requirements

| Requirement | Version |
|---|---|
| Jellyfin | 10.10 or newer |
| File Transformation plugin | Latest |
| .NET runtime | 9.0 (bundled with Jellyfin) |
