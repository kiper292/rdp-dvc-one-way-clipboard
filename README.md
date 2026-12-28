# One-way clipboard for Remote Desktop

A one-way text clipboard over Remote Desktop: copy on your own PC (the **main PC**), paste on the PC you
connect to (the **remote PC**). Nothing goes the other way.

The text travels through the RDP connection you already have, in a dynamic virtual channel (DVC). It is
meant for a remote PC where RDP's own clipboard is turned off.

> **Ask whoever is responsible for the remote PC first.** This program carries your clipboard to the remote
> PC, even where a policy has turned RDP's own clipboard off. Such a policy may be there on purpose.

## How it works

```
copy  ->  clip-plugin.exe  ->  RDP channel  ->  clip-receiver.exe  ->  paste
|------- main PC -------|                       |------- remote PC -------|
```

- **Main PC:** mstsc starts `clip-plugin.exe` when you connect. It watches your clipboard and sends each
  copied text. After the last mstsc window is closed, it ends by itself within a little over a minute.
- **Remote PC:** `clip-receiver.exe` is a tray icon without a window. It keeps the channel open and puts each
  text it receives on the remote clipboard.

Nothing else has to be installed on either PC, and no admin rights are needed.

| Tray icon (remote PC) | Meaning |
|---|---|
| grey | not connected: what you copy does not arrive |
| blue | connected |

Click the icon to open the menu:

- `connected` or `not connected`.
- `no copy yet`, or what became of the last copy, with the time: `last copy: 14:32:07`,
  `last copy too large (14:32:07)` or `last copy could not be set (14:32:07)`.
- `Download file…` is greyed out: only a placeholder for now.
- `Exit` closes the program.

## Install

You need 64-bit Windows with .NET Framework 4.8 on both PCs, and you connect with mstsc, the Remote Desktop
Connection program of Windows.

### 1. Build, on the remote PC

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

The compiler is part of Windows. The result is `bin\clip-receiver.exe` for the remote PC and
`bin\clip-plugin.exe` for the main PC.
The same build also works on the main PC, so `bin\clip-plugin.exe` can be taken from there.

### 2. Main PC

1. Copy `bin\clip-plugin.exe` to a permanent folder. It needs no other file.
2. In that folder, run `.\clip-plugin.exe register`. It shows nothing when it succeeds.
3. Close all mstsc windows and connect again. Do not start mstsc as administrator: it would not find the
   plugin.

### 3. Remote PC

1. In the RDP session, start `bin\clip-receiver.exe`. The icon should turn blue within a few seconds.
   Windows may hide it behind the `^` arrow; drag it out to keep it visible.
2. Copy a text on the main PC and paste it on the remote PC.
3. To start it at every logon, press Win+R, open `shell:startup` and put a shortcut to
   `clip-receiver.exe` there.

### Update or move

- **Main PC:** close all mstsc windows and wait until `clip-plugin.exe` is gone from Task Manager, a little
  over a minute at most. Until then Windows locks the file. Then replace it. If you move it, run
  `.\clip-plugin.exe register` again in the new folder.
- **Remote PC:** choose `Exit` in the tray menu before you build, because Windows locks a running program.
  If you move the folder, update the shortcut.

## Uninstall

**Remote PC**

1. Choose `Exit` in the tray menu.
2. Delete the shortcut in `shell:startup`, and this folder.

**Main PC**

1. Close all mstsc windows and wait until `clip-plugin.exe` is gone from Task Manager, a little over a
   minute at most.
2. Run `.\clip-plugin.exe unregister`. This removes what `register` wrote to the registry.
3. Delete `clip-plugin.exe`, and `%LOCALAPPDATA%\clip-plugin.log` if it is there.

## Good to know

- Only text is sent, without its formatting. A copy without text, such as a picture or files, and an empty
  copy are ignored: the remote clipboard keeps what it had.
- Each text that arrives replaces what is on the remote clipboard.
- A text over 1,000,000 bytes in UTF-8 (about 1 MB) is not sent, and the remote clipboard keeps what it had.
  The tray menu on the remote PC says `last copy too large`. Letters such as Cyrillic ones take two bytes each.
- Nothing is stored to be sent later. If the connection was not there yet, or drops in the middle of a copy,
  **copy the text again** once the icon is blue.
- The same text copied twice within 2 seconds is sent once.
- **Keep the clipboard redirection of mstsc off** (in mstsc: `Show Options`, `Local Resources`, clear
  `Clipboard`). Otherwise a received text comes back to the main PC and counts as a new copy. The 2 seconds
  above stop this only for a single copy that comes back in that time. A slower one, or two copies shortly
  after each other, can go back and forth without end. The same goes for every other program that brings the
  remote clipboard back to the main PC, such as NoMachine with a clipboard in both directions, or Windows'
  clipboard sync across devices.
- Do not start mstsc as administrator.
- The channel needs a real RDP connection. On the remote PC's own console the icon stays grey.
- While a receiver is connected, the main PC does not go to sleep by itself. The screen can still turn off.
- If the icon stays grey in an RDP session, check that you registered the plugin and connected again
  afterwards. If the plugin fails to start, it writes the reason to `%LOCALAPPDATA%\clip-plugin.log` on the
  main PC. The first unexpected error while it runs goes there too, without the copied text. A copy that is
  lost with the connection, or skipped because another program holds the clipboard, leaves no trace there.

## Privacy

- **Every text you copy on the main PC is sent to every connected remote PC that runs the receiver,
  passwords too.** There is no pause. To stop, choose `Exit` in the tray menu on the remote PC, or close the
  connection.
- **Any program in your remote session can open the channel**, in place of the receiver or next to it, and
  get these texts.
- On the remote PC a text is an ordinary clipboard entry. Other programs there can read it, and clipboard
  history, if it is on, may keep it.
- Clearing the clipboard on the main PC, as password managers do after a while, does not clear the remote
  one. A password stays there until the next copy.
- The plugin never puts anything it receives on your clipboard, and uses no network of its own. The receiver
  never reads the remote clipboard.
- Neither program writes the copied texts to a file.

## Protocol

The channel is called `rdp-clip`. Each write is one message in UTF-8, with fields separated by tabs.

| Direction | Message | Meaning |
|---|---|---|
| to main PC | `hello`, `1` | first message on every new channel |
| both | `beat` | sent by the remote PC every 10 seconds, and answered |
| to remote PC | `clip`, id, seq, total, text | one piece of a copied text |
| to remote PC | `toobig` | the last copy was too large to send |

A text is cut into pieces of at most 3500 bytes, without splitting a character. `seq` counts from 1 to
`total`, and all pieces of one copy have the same id. The text is the rest of the message, with its tabs and
line breaks. The receiver drops a copy whose pieces do not all arrive in order.

The receiver writes nothing but `hello` and `beat`. The plugin ignores messages over 4000 bytes, and drops a
channel that has been silent for 60 seconds. The receiver opens a new channel if it has heard nothing for 30
seconds.

## Tests

`build.ps1` builds the tests too:

```
bin\tests.exe
bin\live.exe
```

Both use your clipboard: copy nothing while they run. They put its text back at the end; anything else that
was on it, such as a picture or files, is lost. Do not run `tests.exe` on a main PC that is connected: the
test texts would be sent to the remote PC.

`tests.exe` tests the parts of both programs. `live.exe` plays mstsc against the real `clip-plugin.exe` and
takes about a minute and a quarter. It registers the plugin for your user and removes it again. It refuses to
run where the plugin is already registered. While a real mstsc is running, it skips the check that the plugin
ends by itself.

## License

MIT, see `LICENSE`. The channel and plugin code is modelled on Microsoft's
[RDP DVC plugin samples](https://github.com/microsoft/rdp-dvc-plugin-samples), also MIT: see
`THIRD-PARTY-NOTICES.txt`.
