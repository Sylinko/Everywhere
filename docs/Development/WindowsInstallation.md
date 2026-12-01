# Windows installation and updates

Use the same EXE installer for direct downloads, in-app updates, and Microsoft Store distribution. The caller selects the installation experience through command-line parameters; the recorded distribution source does not select an update mode.

## Direct installation

Run the installer without silent parameters to show the installation wizard. If Everywhere does not close within the shutdown timeout, the user can retry, force close and continue, or cancel. Launching Everywhere after installation follows the user's checkbox selection.

## In-app updates

`WindowsUpdateHandler` starts the installer with:

```text
/SILENT /SP- /NORESTART /CLOSEAPPLICATIONS /APPUPDATE /LAUNCH
```

The application waits for the shell's elevation request and process creation before requesting its own shutdown. Cancelling UAC or failing to start the installer leaves the application running. This handoff does not wait for Setup initialization or installation completion.

Setup shows progress without an installation wizard. `/APPUPDATE` tells it to wait for the application's own shutdown instead of sending another shutdown request. After the timeout, it force closes remaining processes belonging to the target installation without asking for confirmation. It checks that they have exited before proceeding. `/NOCLOSEAPPLICATIONS` and `/NOFORCECLOSEAPPLICATIONS` remain available to opt out of closing or forced termination.

Successful installation relaunches Everywhere using the desktop user's identity. Terminal failures remain visible because the application has already exited and cannot report the result. `/NORESTART` prevents an automatic system restart.

## Microsoft Store EXE submission

Configure these installer parameters in Partner Center:

```text
/VERYSILENT /SUPPRESSMSGBOXES /SP- /NORESTART /CLOSEAPPLICATIONS /DIST=msstore
```

Do not add `/APPUPDATE`: a Store-initiated installation must request cooperative shutdown itself if Everywhere is running. Do not add `/LAUNCH`: installation should finish without opening the application.

This entry point hides installer progress and suppressible failure dialogs; UAC can still appear. Shutdown timeout handling uses the same scoped force-close fallback as in-app updates. A terminal failure writes the Setup log and returns a nonzero exit code for the Store to report.

Configure installer return-code handling in Partner Center. In particular, code `0` means success, code `2` means cancellation, and code `7` means installation could not proceed during preparation, including failure to close Everywhere or remove the previous version. Code `7` is a miscellaneous installation failure, not an indication that the app is already installed. Publish a troubleshooting URL for this code explaining how to close Everywhere, retry installation, and locate the Setup log. Keep the other [Inno Setup exit codes](https://jrsoftware.org/ishelp/topic_setupexitcodes.htm) classified according to their documented meanings.

Setup logging is enabled in `tools/installer.iss`; Inno writes `Setup Log ... .txt` files in the installing account's temporary directory.

For EXE submissions, the Store distributes the submitted installer to new customers; existing users continue to receive updates through Everywhere's updater. Publish each new Store installer at a versioned, immutable HTTPS URL and update the Partner Center submission. The installer must be standalone and the installer and its PE files must meet Microsoft's signing requirements.

Official references:

- [Microsoft Store EXE/MSI package requirements](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msi/app-package-requirements)
- [Installer parameters and return-code handling](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msi/upload-app-packages)
- [Updates for Store EXE/MSI applications](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msi/publish-update-to-your-app-on-store)
