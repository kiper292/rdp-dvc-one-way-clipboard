# One-way clipboard for Remote Desktop

A one-way text clipboard over Remote Desktop: copy on your own PC (the **main PC**), paste on the PC you
connect to (the **remote PC**). You can also [download files](#download-files) from the main PC: you ask on
the remote PC, then pick the files on the main PC. No text and no file goes the other way.

Text and files travel through the RDP connection you already have, in dynamic virtual channels (DVC). The
program is meant for a remote PC where RDP's own clipboard is turned off.

> **Ask whoever is responsible for the remote PC first.** This program carries your clipboard, and the files
> you pick, to the remote PC, even where a policy has turned RDP's own clipboard off. Such a policy may be
> there on purpose.

## How it works

```
copy  ->  clip-plugin.exe  ->  RDP channel  ->  clip-receiver.exe  ->  paste
|------- main PC -------|                       |------- remote PC -------|
```

- **Main PC:** mstsc starts `clip-plugin.exe` when you connect. It watches your clipboard and sends each
  copied text. When the remote PC asks for files, it shows the Open dialog. After the last mstsc window is
  closed, it ends by itself within a little over a minute.
- **Remote PC:** `clip-receiver.exe` is a tray icon without a main window. It keeps the text channel open and
  puts each text it receives on the remote clipboard. It also runs the downloads.

Nothing else has to be installed on either PC, and no admin rights are needed.

The icon is a clipboard with a white arrow down.

| Tray icon (remote PC) | Meaning |
|---|---|
| grey | not connected: what you copy does not arrive |
| blue | connected |

Click the icon to open the menu:

- `One-way clipboard: connected` or `One-way clipboard: not connected`. The icon's tooltip says the same.
- `No copy yet`, or what became of the last copy, with the time: `Last copy: 14:32:07`,
  `Last copy too large (14:32:07)` or `Last copy could not be set (14:32:07)`.
- `Download files…` fetches files from the main PC. It is greyed out while not connected.
- While a download is running, that item reads `Cancel download` instead. It stops the download and closes
  its progress or folder window, also while the Open dialog is up on the main PC, which closes too. While the
  message at the end of a download is open, the item is greyed out until you have answered it.
- `Exit` closes the program. A running download is stopped.

## Install

You need 64-bit Windows with .NET Framework 4.8 on both PCs, and you connect with mstsc, the Remote Desktop
Connection program of Windows.

### 1. Get the two programs

Download the zip of the latest [release](https://github.com/kiper292/rdp-dvc-one-way-clipboard/releases) and
unpack it. `clip-receiver.exe` is for the remote PC and `clip-plugin.exe` for the main PC.

Or build them from the source, on either PC. The compiler is part of Windows, and the two programs are then in
the folder `bin`:

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

### 2. Main PC

1. Copy `clip-plugin.exe` to a permanent folder. It needs no other file.
2. In that folder, run `.\clip-plugin.exe register`. It shows nothing when it succeeds.
3. Close all mstsc windows and connect again. Do not start mstsc as administrator: it would not find the
   plugin.

### 3. Remote PC

1. In the RDP session, put `clip-receiver.exe` in a permanent folder and start it. The icon should turn blue
   within a few seconds. Windows may hide it behind the `^` arrow; drag it out to keep it visible.
2. Copy a text on the main PC and paste it on the remote PC.
3. To start it at every logon, press Win+R, open `shell:startup` and put a shortcut to
   `clip-receiver.exe` there.

### Update or move

Do it in this order:

1. **Remote PC:** choose `Exit` in the tray menu, because Windows locks a running program. Then
   replace `clip-receiver.exe`, or build.
2. **Main PC:** close all mstsc windows and wait until `clip-plugin.exe` is gone from Task Manager, a little
   over a minute at most. Until then Windows locks the file. Then replace it. If you move it, run
   `.\clip-plugin.exe register` again in the new folder.
3. **Remote PC:** connect again and start `clip-receiver.exe`. If you moved the folder, update the
   shortcut.

Downloading files needs a current version of **both** programs. With an old `clip-plugin.exe` on the main PC,
text goes on working, and `Download files…` says that you have to update it.

## Download files

You start on the remote PC. The first dialog then **comes on the main PC**, not where you clicked. The next
ones are on the remote PC again.

1. **Remote PC:** click the tray icon and choose `Download files…`.
2. **Main PC:** an Open dialog appears: `The remote PC asks for files: choose what to send`. Pick one file or
   several, and press `Open`. `Cancel` ends the download. Until you have answered, the remote PC shows
   nothing.
3. **Remote PC:** choose the folder to save in and press `Save here`. The first time, the dialog starts in
   Downloads, later in the folder you used last. `Cancel` ends the download.
4. **Remote PC:** Windows' copy window shows how far it is, with pause and cancel. It closes at the end,
   and if all went well no message follows. A small download can be over before you see it.

- You can pick files of any size, also empty ones, but no folders. One download runs at a time.
- Nothing is overwritten. If `name.ext` is taken, the file is saved as `name (2).ext`, then `name (3).ext`.
- Each file keeps the time of its last change.
- To stop a download, press cancel in the copy window or choose `Cancel download` in the tray menu.
- A file that arrives is first called `name.ext.part`, or `download.part` if that name would be too long for
  the folder, already with its full size. After a cancel, an error or a lost connection it is deleted, and the
  finished files stay. A download cannot be resumed: start it again. A `.part` file can stay behind if
  `clip-receiver.exe` is killed, if the remote PC loses power, if another program holds the file, or if you
  choose `Exit` or sign off while the folder's disk or network does not answer for about 3 seconds. You may
  delete it.
- While paused, the transfer stops; at most 1 MiB that is already under way still arrives.
- Text copies go on during a download, also while it is paused or a dialog is open.
- A file that cannot be copied, for example because another program has locked it, or because it is too big for
  the disk's file system, is skipped. So is a file whose name is too long for the folder, or is one that
  Windows keeps for a device, such as `CON`, and a file on the main PC whose full path, with its folders, has
  260 characters or more. A message at the end names such files, the first ten if there are more.
- If the disk is full, or you may not write to the folder, the download stops:
  `The files could not be saved:` with the reason, and on a new line `Finished files were kept.`
- `The file window could not be shown on the main PC.` means that the Open dialog failed there. The reason is
  in `%LOCALAPPDATA%\clip-plugin-files.log` on the main PC, if it was the first error of a download since the plugin started.
- A file that is changed on the main PC during the copy can arrive as a mix of old and new, as with any copy
  of a file that is in use.
- `A file window is already open on the main PC.` means that there is an Open dialog there already, asked for
  by another program or remote session. What you pick in it goes to that one, not to you. So press `Cancel`
  in it, then try again.

mstsc can share your drives itself (`Show Options`, `Local Resources`, `More`, `Drives`). That works in both
directions and is separate from this program.

## Uninstall

**Remote PC**

1. Choose `Exit` in the tray menu.
2. Delete the shortcut in `shell:startup`, and this folder. Files you downloaded stay where you saved them.

**Main PC**

1. Close all mstsc windows and wait until `clip-plugin.exe` is gone from Task Manager, a little over a
   minute at most.
2. Run `.\clip-plugin.exe unregister`. This removes what `register` wrote to the registry.
3. Delete `clip-plugin.exe`, and `%LOCALAPPDATA%\clip-plugin.log` and `%LOCALAPPDATA%\clip-plugin-files.log`
   if they are there.

## Good to know

- The clipboard carries only text, without its formatting. A copy without text, such as a picture or files,
  and an empty copy are ignored: the remote clipboard keeps what it had. For files, use `Download files…`.
- Each text that arrives replaces what is on the remote clipboard.
- A text over 1,000,000 bytes in UTF-8 (about 1 MB) is not sent, and the remote clipboard keeps what it had.
  The tray menu on the remote PC says `Last copy too large`. Letters such as Cyrillic ones take two bytes each.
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
- The program needs a real RDP connection. On the remote PC's own console the icon stays grey.
- While a receiver is connected, the main PC does not go to sleep by itself. The screen can still turn off.
- If the icon stays grey in an RDP session, check that you registered the plugin and connected again
  afterwards. If the plugin fails to start, it writes the reason to `%LOCALAPPDATA%\clip-plugin.log` on the
  main PC. The first unexpected error of the clipboard while it runs goes there too, without the copied text.
  A copy that mstsc refuses while the connection is open counts as such an error: copy the text again.
  A copy that is lost with the connection, or skipped because another program holds the clipboard, leaves no
  trace there.
- Errors of downloading files on the main PC have their own log, `%LOCALAPPDATA%\clip-plugin-files.log`, next
  to the other one. It gets the first unexpected error, without names or paths of files. A file that cannot be
  read and a lost connection are not logged.

## Privacy

- **Every text you copy on the main PC is sent to every connected remote PC that runs the receiver,
  passwords too.** There is no pause. To stop, choose `Exit` in the tray menu on the remote PC, or close the
  connection.
- **Any program in your remote session can open the text channel**, in place of the receiver or next to it,
  and get these texts.
- **Any program in your remote session can also make the Open dialog appear** on your main PC, and gets the
  files you pick in it. The dialog does not say which program or which remote PC asks. If it appears and you
  did not ask for files, press `Cancel`. Such a program can ask again after every `Cancel`, and only closing
  the connection stops that. After `Open` it can fetch the files later, as they are then, as long as the
  connection lasts.
- The main PC shows nothing while files are sent. To stop, cancel on the remote PC or close the connection.
- Only the files you pick are sent, each with its name, size and time of last change, and without its path.
  Their number and total size go as soon as you press `Open`, also if you then cancel on the remote PC.
- The remote PC cannot name a file or folder on the main PC. It can ask for the dialog, set the pace and
  cancel, which also closes the dialog. It learns whether you cancelled the dialog, one was already open or
  it could not be shown, and about the files you picked: what is listed above, their contents, and which of
  them could not be read.
- On the remote PC a text is an ordinary clipboard entry. Other programs there can read it, and clipboard
  history, if it is on, may keep it.
- Clearing the clipboard on the main PC, as password managers do after a while, does not clear the remote
  one. A password stays there until the next copy.
- The plugin never puts anything it receives on your clipboard or into a file, and uses no network of its
  own. The receiver never reads the remote clipboard.
- Neither program writes the copied texts to a file.

## Protocol

There are two channels: `rdp-clip` for text and `rdp-clip-file` for files. Both separate fields with tabs.

### Text: `rdp-clip`

Each write is one message in UTF-8.

| Direction | Message | Meaning |
|---|---|---|
| to main PC | `hello`, `1` | first message on every new channel |
| both | `beat` | sent by the remote PC every 10 seconds, and answered |
| to remote PC | `clip`, id, seq, total, text | one piece of a copied text |
| to remote PC | `toobig` | the last copy was too large to send |

A text is cut into pieces of at most 3500 bytes, without splitting a character. `seq` counts from 1 to
`total`, and all pieces of one copy have the same id. The text is the rest of the message, with its tabs and
line breaks. The receiver drops a copy whose pieces do not all arrive in order.

On this channel the receiver writes nothing but `hello` and `beat`. The plugin ignores messages over 4000
bytes, and drops a channel that has been silent for 60 seconds. The receiver opens a new channel if it has
heard nothing for 30 seconds.

### Files: `rdp-clip-file`

The receiver opens one channel for each download and closes it at the end.

| Direction | Message | Meaning |
|---|---|---|
| to main PC | `pick` | first message: show the Open dialog |
| to main PC | `go` | the folder is chosen: send |
| to main PC | `ack`, n | n bytes of file data have arrived so far, over all files |
| to main PC | `cancel` | stop |
| both | `beat` | sent by the remote PC every 10 seconds, and answered from `pick` to the end |
| to remote PC | `none` | the Open dialog was cancelled |
| to remote PC | `busy` | an Open dialog is already open |
| to remote PC | `error` | the Open dialog could not be shown |
| to remote PC | `files`, count, bytes | what was picked |
| to remote PC | `file`, size, time, name | a file begins; the time is in UTC ticks |
| to remote PC | data | up to 32 KiB of the file |
| to remote PC | `end` | the file is complete |
| to remote PC | `failed`, name | the file could not be read, or not to its end; also in place of `file` |
| to remote PC | `done` | nothing more will come |

Messages to the main PC are UTF-8 text, as on the text channel. Those to the remote PC begin with a byte `L`
(a message of the table) or `D` (file data). The plugin has at most 1 MiB of data under way that is not
acknowledged. The receiver acknowledges every 128 KiB, and nothing while paused. It gives up after 30 seconds
without a message, the plugin after 60 seconds. Here too the plugin ignores messages over 4000 bytes.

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
takes about a minute and a quarter. The plugin's Open dialog appears a few times, for a moment, twice over an
empty window that fills the screen, and the test types into it: leave it alone. `live.exe` registers the
plugin for your user and removes it again. It refuses to run where the plugin is already registered. While a
real mstsc is running, it skips the check that the plugin ends by itself.

## License

MIT, see `LICENSE`. The channel and plugin code is modelled on Microsoft's
[RDP DVC plugin samples](https://github.com/microsoft/rdp-dvc-plugin-samples), also MIT: see
`THIRD-PARTY-NOTICES.txt`.
