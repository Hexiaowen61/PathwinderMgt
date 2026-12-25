## Introduction

Pathwinder Manager is a Windows desktop tool that adds file path redirection to any installed program through a visual interface — no code changes required.

For example, most programs create data files under `C:\Users\<name>\AppData`, and some scatter data files in other places too. This tool redirects those files to a folder you choose without affecting how the program runs.

In short, if a program writes data into a folder you don't want it to use, redirect those writes elsewhere.

Worried about too many folders? Add multiple rules, or cover them all with a single parent folder.

Drop a `.lnk` or `.exe`, configure rules, then rewrite the shortcut so the program applies redirection automatically at startup.

## Notes

- Many programs install themselves into the user folder (typically `C:\Users\<name>\AppData\Local\Programs`). That overlaps the built-in `C:\Users` rule and makes the program fail to start. Programs installed there need manual handling before they can start normally.

  Several solutions:

  1. Move the program to a folder outside `C:\Users`, then import the `.exe` from that folder.

  2. Disable the `C:\Users` rule in the redirection rules and define rules manually.

  3. Junction migration (an advanced version of solution 1): move the whole folder to another drive — for example move `C:\Users\<name>\AppData\Local\Programs` to `D:\APP\Programs` — then create a junction at the original path pointing to the new location:

     ```cmd
     mklink /J "C:\Users\<name>\AppData\Local\Programs" "D:\APP\Programs"
     ```

     Afterwards the original path still exists and the path string is unchanged, but every read and write is transparently redirected by the file system to the new location. Compared with solution 1 it needs no application configuration at all: no rule changes, no re-registration, and it also works for programs that are not injected. The trade-off is that the real location of this path moves to another drive, so remember where the data actually lives when troubleshooting.

- The loader can only start new processes: close the program first, then launch it from the managed shortcut.
- A drive root (e.g. `C:\`) cannot be an origin or a target.
- If the program needs admin rights, the managed shortcut must run as administrator too, otherwise injection fails.
- Rule changes are written to the workspace config immediately; running programs apply them after a restart.
- Do not install into a protected folder (e.g. Program Files); prefer a user folder or drive D.
