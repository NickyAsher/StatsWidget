# StatsWidget

A small, low-resource desktop widget for Windows 11. It sits on the desktop behind your windows and shows:

- **PC stats:** CPU, RAM, free space on each drive, and load, temperature and VRAM for NVIDIA GPUs
- **Spotify:** the current song, with previous, play/pause and next
- **Discord VIPs:** the latest message from people you choose
- **Discord calls:** the channel, who's in it and who's talking, only while you're in a call
- **Bluetooth:** connected devices, with battery level where Windows knows it
- **Claude:** a button that opens the Claude desktop app

It uses about 0.01% CPU and 50 MB of memory (measured on one PC).

## Install

You need 64-bit Windows 11. There's nothing else to install: it builds with the C# compiler that comes with Windows.

1. Download or clone this folder to wherever you want to keep it.
2. In PowerShell, from that folder, run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File build.ps1
   ```

3. Open `StatsWidget.exe`. Press Win+D if it's hidden behind your windows.

Drag the widget to move it. Right-click it for options, including **Start with Windows**.

Sections for things you don't have, such as an NVIDIA GPU or Spotify, stay hidden.

## Connect Discord (optional)

Discord only gives this kind of access to an app's owner and the testers they list, so you need your own free Discord app. You don't need a client secret or a bot token.

1. In the [Discord Developer Portal](https://discord.com/developers/applications), create a **New Application**.
2. On the **OAuth2** page, turn on **Public Client**, add the redirect `http://localhost`, and save.
3. If there's an **App Testers** page, add yourself.
4. On **General Information**, copy the **Application ID**.
5. With Discord open, right-click the widget, choose **Connect Discord**, paste the ID, and approve the pop-up in Discord.

If it doesn't connect, right-click the widget: the reason is shown in the menu.

### Add VIPs

Right-click the widget and open **VIP people**. Pick someone who recently messaged you, or add them by username.

A VIP's first message has to be a DM that notifies you, so be tabbed out of Discord for it. That tells the widget which chat is theirs. After that, their DMs show with or without a notification. Messages in servers and groups show only when Discord notifies you.

Click a message to clear it.

## Privacy

- Discord's `messages.read` permission covers all your chats. The widget follows only your DMs with your VIPs. To find a VIP's DM chat, it may ask Discord what kind of chat a notification came from.
- Message text is kept in memory only, never saved. Anyone who can see your desktop can read it.
- Your Discord sign-in is saved encrypted for your Windows account in `StatsWidget.discord.dat`. Your VIP list, app ID and widget position are saved next to it as text files. **Don't share these files.** Git ignores them.
- The widget goes online only to sign in to Discord, renew that sign-in or cancel it.
- To remove access, right-click and choose **Disconnect Discord**.

## Bluetooth battery

The widget shows the battery levels Windows already has, and never sends battery requests to devices. During development, one such request appeared to make a keyboard unpair itself. The one device it opens is a DualSense controller, and only to listen.
