# In-place upgrade workflow

The installer compares the installed bridge executable's `--version` against the new installer version. It allows reinstalling the same version and rejects downgrades.

Before Inno Setup checks for files in use, the upgrade script stops the registered `GEXMaestroBridgeService` Windows service and waits up to 60 seconds for it to stop. Setup cancels preparation if the service fails to stop or a console instance from the installation folder is still running. It backs up the current installation under `%ProgramData%\GEXMaestroBridge\upgrade`.

Setup preserves `appsettings.json` and leaves it in the installation folder on uninstall. Setup skips the setup type and network pages during an upgrade. Fresh installs run `configure.ps1` to configure the service and firewall.

After upgrading, Setup starts the Bridge if the service was running or its startup type is Automatic. The Bridge restores the enabled devices from the existing catalog when it starts. A service set to Manual that was already stopped stays stopped.

On installation failure, the rollback script restores the backed-up installation and restarts the service if it had been running. This is a best-effort file-level rollback, **not a fully transactional rollback**: Inno Setup may have modified its uninstall database and external driver state. Test Windows service and console upgrades before publishing.

The default device catalogs remain in `%ProgramData%\MaestroOscService` across uninstall and reinstall. Setup backs them up before an in-place upgrade and restores a catalog from that backup if the file is missing. Keep custom catalogs outside the installation folder. If you set the catalog location with a service command-line override, reapply the same path when recreating the service after an uninstall.

Existing installations from the earlier prototype used inconsistent executable and service names and may need manual migration.
