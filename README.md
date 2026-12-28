# CodexMeter

[English](README.md) · [简体中文](README.zh-CN.md)

CodexMeter is a portable Windows x64 desktop widget for viewing local Codex Desktop model calls and token usage. Statistics are computed offline from local session logs.

## Download

Download [CodexMeter.exe](https://github.com/harmonwei/CodexMeter/releases/download/v1.1.0/CodexMeter.exe) from the [v1.1.0 release](https://github.com/harmonwei/CodexMeter/releases/tag/v1.1.0) and run it. The executable bundles .NET.

## Screenshots

| Compact widget | Expanded 30-day view |
| --- | --- |
| ![Compact widget showing 24-hour usage](docs/images/compact.png) | ![Expanded widget showing 30-day usage and the token breakdown](docs/images/details.png) |

## Usage

- Switch between the last 24 hours, today, and the last 7, 14, or 30 days. Today starts at local midnight. The widget and tray share the selected range, and the app remembers it across restarts.
- Click the widget to open or close details. Hover over a chart bar for its time range and call count. Drag the widget to move it between displays.
- View calls from the main conversation, subagents, and automated reviews. Use the checkbox to include automated reviews in the total.
- Right-click the widget or tray icon to refresh, toggle always-on-top or login startup, reset the position, or exit. Click the tray icon to show or hide the widget.

## How usage is counted

The app reads JSONL and Zstandard-compressed session logs under `%CODEX_HOME%` (defaults to `%USERPROFILE%\.codex`). One call is one model response with recorded usage. Responses are deduplicated by response ID. Cached tokens are part of input, and reasoning tokens are part of output. The totals describe local activity. Billing and subscription quotas are tracked separately by OpenAI.

The app keeps its index and settings under `%LOCALAPPDATA%\CodexMeter`. It stores usage metadata and log positions without storing conversation content or reading authentication files. Only sessions with supported local response-level usage records contribute to totals.

## Build

On Windows with the .NET 10 SDK, run `.\build.ps1` to build, run regression tests, and publish the self-contained x64 executable to `artifacts\win-x64`. The initial dependency restore requires access to NuGet.
