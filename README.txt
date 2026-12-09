Activity Agent - Windows installable version

Features
- Runs without a console window; the tray icon remains in the notification area.
- Left- or right-click the tray icon to open the menu. It lets you enable/disable startup, edit app-name mappings and exclusion lists, choose a custom icon, restore the default icon, view logs, or exit.
- The startup setting is written to the current user's Run registry key, so Windows Task Manager > Startup apps can manage it too.
- Supports selecting .ico, .png, .jpg, .jpeg, and .bmp images for the tray icon.
- Runs as a self-contained Windows x64 application; the target computer does not need the .NET runtime installed.
- Settings are stored at:
  %LOCALAPPDATA%\ActivityAgent\settings.json
- SQLite activity history and logs are stored at:
  %LOCALAPPDATA%\ActivityAgent\activity.db
- App usage statistics include visit counts and foreground duration. The statistics page can filter the last hour, day, week, month, year, or a custom calendar-selected date range. Click a table header to sort by category, name, count, or duration in either direction; a custom-drawn duration chart shows the top applications for the selected range.
- Existing agent.log entries are imported into SQLite on the next launch; the old text log is then removed. The database retains at most 20,000 entries and 90 days of history.

Build an installer
1. Stop the currently running version first, so the old and new copies do not compete for port 12000.
2. Install the .NET 8 SDK.
3. Install Inno Setup 6.
4. Review the ListenIp, ListenPort, and Token constants at the top of Program.cs. They must match your existing server-side receiver configuration. The current values were preserved from the supplied source.
5. Double-click build-installer.bat.
6. The setup program is created at output\ActivityAgent-Setup.exe.

Icon customization
- Replace app.ico before building to change the executable's default icon and the initial tray icon.
- After installation, click either mouse button on the tray icon > “更换托盘图标…” to select an ICO or ordinary image file. The selected image is copied/converted into the current user's LocalAppData folder, so the original image can be moved or deleted afterward.
- Choose “恢复默认图标” to return to the bundled app.ico icon.

App recognition and editable rules
- Click either mouse button on the tray icon and choose “映射排除与设置…” to edit the rules, or choose “查看运行日志” to open the settings window directly on the “最近记录” page.
- Name mappings support a process name, an optional “window title contains” condition, an optional stable App ID, a display name, and an editable category.
- The settings window has separate “应用统计” and “最近记录” pages.
- Minecraft Java Edition is recognized when a java/javaw process has “Minecraft” in its foreground window title; Minecraft Bedrock and mstsc (Remote Desktop Connection) also have default mappings.
- For other applications, the agent tries the executable file description as a fallback before displaying the raw process name.
- The window title is inspected only on the local PC for recognition; it is not logged or sent to the server. Executable paths and app icons are not sent either.
- The former built-in excluded process and window-class lists are included as editable defaults in settings.json and in the tray editor.

Read-only statistics API
- `GET http://<listen-ip>:<port>/ws/api/usage` returns application category, name, visit count, and duration in seconds, ordered by duration descending.
- To filter a time range, provide both ISO 8601 parameters: `?from=2026-11-14T00:00:00Z&to=2026-11-15T00:00:00Z`.
- For non-loopback connections, the endpoint uses the same Token setting and validation as the WebSocket listener. Send it as `Authorization: Bearer <token>`. Loopback and disabled-token behavior match the existing listener settings.
- Excluded processes are matched by process name, with or without an .exe suffix.

Startup behavior
- Click either mouse button on the tray icon and tick “开机时自动启动”. This creates/removes the current-user Run entry.
- The app also appears in Windows Task Manager > Startup apps. You can disable/enable it there.
- The installer does not force startup on. If the program is uninstalled, its Run entry is removed.

Important notes
- The listener is still bound to 192.168.1.22:12000 and /ws/, just like the supplied program. If the computer's IP changes, update ListenIp and rebuild.
- If the listener fails to start, check the URL ACL reservation, IP address, and port. The detailed error is available from the tray menu’s “查看运行日志” page.
- The Token is compiled into the application. Do not distribute the same build to untrusted people; use a private, strong token consistent with the receiving server.
