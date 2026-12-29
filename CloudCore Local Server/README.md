# CloudCore Local Server

CloudCore Local Server runs PHP sites with a choice of the built-in PHP server, Apache, or Nginx and a choice of MariaDB or MySQL. Open **About** to see **Publisher: CloudCoreSoft** and visit the publisher website. [CloudCoreSoft](https://cloudcoresoft.com/)

## Install or update

1. Run the full `Setup.exe` on a supported Windows 10 or Windows 11 x64 PC and accept the administrator prompt. On a fresh installation, Setup defaults to `C:\ccserver`. Setup checks for the Microsoft .NET Desktop Runtime 10 (x64) and Microsoft Visual C++ v14 Redistributable (x64). If either is missing, Setup downloads and verifies it before installing the app. [Microsoft .NET supported Windows versions](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions)
2. Open **CloudCore Local Server** from the Start menu. Select **Install components** to prepare all six components, or select **phpMyAdmin** to install only the packages it needs. The full installer includes all six archives for offline verification and extraction. With the smaller installer, the app downloads any missing packages over HTTPS. The six ZIPs total about 427 MiB.
3. To update, close the app and run the new version's `Setup.exe`. Setup uses the registered installation folder for an in-place update. To move an earlier installation from Program Files to `C:\ccserver`, uninstall it through Windows **Settings → Apps** and then run the new installer.

Uninstalling preserves the `www` directory and user projects. The saved project selection, other preferences, extracted packages, and database files stay under `%LOCALAPPDATA%\CloudCoreSoft\LocalServer`. MariaDB uses the `database` directory and MySQL uses `mysql-database`. Each database keeps its own credentials and databases.

## Run a project

1. Use a subfolder of `C:\ccserver\www` for each project, such as `C:\ccserver\www\my-project`. For a fresh profile and default installation, `www` is the initial web root for PHP, Apache, and Nginx. Select **Choose folder** to serve a specific project. For WordPress, select its installation folder. For Laravel, select the project's `public` folder, such as `C:\ccserver\www\my-project\public`. The starter page in `www` lets you try PHP right away.
2. Under **Web server**, select PHP, Apache, or Nginx. Start the selected server and select **Open site**. The default address is `http://127.0.0.1:8080/`.
3. Under **Database**, select MariaDB or MySQL and start the selected server. Create the project's database in phpMyAdmin or through the SQL console. Connect from your project using TCP host `127.0.0.1`, the selected server's port, and the database name and credentials. The default ports are `3307` for MariaDB and `3308` for MySQL. Both default to InnoDB for new tables. [MariaDB InnoDB](https://mariadb.com/docs/server/server-usage/storage-engines/innodb) · [MySQL storage engine defaults](https://dev.mysql.com/doc/refman/8.4/en/storage-engine-setting.html)

Run one web server and one database at a time. Stop the selected server to switch engines or change its port. Choose an unused TCP port from 1 to 65535. HTTP port 80 opens at `http://127.0.0.1/` and MySQL can use port 3306. Each Start button checks its own port. Use distinct ports for servers running at the same time. Check **Activity** for startup messages and errors. Closing the app stops the running servers.

Servers listen on the local IPv4 loopback address by default. The built-in PHP mode serves HTTP with an `index.php` fallback. Apache and Nginx run PHP through FastCGI. Apache supports the `RewriteEngine`, `RewriteBase`, `RewriteCond`, and `RewriteRule` directives in `.htaccess`. Nginx serves existing files and falls back to the root `index.php` for application routes. [PHP built-in web server manual](https://www.php.net/manual/en/features.commandline.webserver.php) · [Apache rewrite module](https://httpd.apache.org/docs/2.4/mod/mod_rewrite.html) · [Nginx for Windows](https://nginx.org/en/docs/windows.html)

## Manage a database

Select MariaDB or MySQL, then click **phpMyAdmin**. The button is available when the dashboard is idle, including on first launch. The app verifies and installs any missing packages for PHP, the selected database, and phpMyAdmin. It then starts the database if needed and opens the sign-in page. Select **Copy password** in CloudCore Local Server, then sign in as `root` with the copied password. phpMyAdmin uses cookie authentication and connects through the selected database's local TCP port. [phpMyAdmin 5.2.3](https://www.phpmyadmin.net/files/5.2.3/)

After opening phpMyAdmin from the dashboard, you can return to `http://localhost/phpmyadmin` from the same PC while CloudCore Local Server is running. The shortcut uses local HTTP port 80. If another app owns port 80, use the dashboard's **phpMyAdmin** button to open its direct local address. A running project server also redirects local requests at `http://localhost:<web-port>/phpmyadmin` to phpMyAdmin.

To use the command line, select **Copy password**, then **SQL console**. Paste the password at the console prompt. The input stays hidden.

## Open the project website from another device

Select Apache or Nginx, enable **Network access**, and start the web server. This setting shares the project website over IPv4. phpMyAdmin, MariaDB, and MySQL stay on loopback.

- **On the same network**, open the host PC's LAN IPv4 address and the web server port from the other device. For example, use `http://192.168.1.20:8080/` if the PC's LAN address is `192.168.1.20` and its web port is `8080`. If Windows Defender Firewall blocks the request, add an inbound TCP allow rule on the host for the website's port and applicable network profile. [Microsoft firewall rule instructions](https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/windows-firewall/configure#create-an-inbound-port-rule)
- **From the internet**, use the public IPv4 address and the external HTTP port. If the host is behind a router that performs NAT, forward the external TCP port to the PC's LAN IPv4 address and the project's HTTP port. For example, external port `80` can forward to internal port `8080`. From outside the LAN, open `http://<public-ip>/` for port 80 or `http://<public-ip>:<external-port>/` for another port. Make firewall and router changes yourself if needed, and limit them to the project website port. [Router port forwarding example](https://www.tp-link.com/us/support/faq/1106/)

If the router's WAN address is private or within `100.64.0.0/10`, another NAT layer may be upstream. When your internet provider uses carrier-grade NAT, ask whether it can provide a publicly reachable IPv4 address for inbound connections. [IETF shared address space](https://www.rfc-editor.org/rfc/rfc6598.html) · [WAN address troubleshooting](https://www.tp-link.com/us/support/faq/785/)

## Build

Install the .NET 10 SDK and Inno Setup 7. Save the six upstream ZIPs together with their original filenames. Run this command from the repository root, with `-ComponentArchiveDirectory` pointing to that directory. Pass `-InnoCompiler` with the full path to `ISCC.exe` if the script cannot locate it. [Inno Setup downloads](https://jrsoftware.org/inno-setup/downloads)

| Component | Archive |
| --- | --- |
| PHP 8.4.28 | [php-8.4.28-nts-Win32-vs17-x64.zip](https://downloads.php.net/~windows/releases/archives/php-8.4.28-nts-Win32-vs17-x64.zip) |
| MariaDB 11.4.14 | [mariadb-11.4.14-winx64.zip](https://archive.mariadb.org/mariadb-11.4.14/winx64-packages/mariadb-11.4.14-winx64.zip) |
| Apache 2.4.71 | [httpd-2.4.71-261112-Win64-VS18.zip](https://www.apachelounge.com/download/VS18/binaries/httpd-2.4.71-261112-Win64-VS18.zip) |
| Nginx 1.30.8 | [nginx-1.30.8.zip](https://nginx.org/download/nginx-1.30.8.zip) |
| MySQL 8.4.13.1 | [mysql-8.4.13.1-winx64.zip](https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-8.4.13.1-winx64.zip) |
| phpMyAdmin 5.2.3 | [phpMyAdmin-5.2.3-all-languages.zip](https://files.phpmyadmin.net/phpMyAdmin/5.2.3/phpMyAdmin-5.2.3-all-languages.zip) |

```powershell
& '.\CloudCore Local Server\Packaging\Build-Setup.ps1' -ComponentArchiveDirectory '.\component-archives'
```

The script publishes for Windows x64, checks publisher metadata, verifies the bundled archives, and writes `artifacts\cloudcore-local-server\installer\1.3.1\Setup.exe` with its SHA-256 printed to the console. Omit `-ComponentArchiveDirectory` to build the smaller installer that downloads components on first use. Use `-OutputDirectory` to keep both builds in separate folders.

## Verify

Run the smoke test from the repository root in an interactive Windows session. It checks the published executable metadata and the visible About label and link, then saves screenshots.

```powershell
$localServerQa = Join-Path $PWD 'artifacts\cloudcore-local-server\verification'
dotnet publish '.\CloudCore Local Server\CloudCoreLocalServer.csproj' -c Release -r win-x64 --self-contained false -o "$localServerQa\publish"
dotnet run --project '.\CloudCore Local Server\Smoke\CloudCoreLocalServer.Smoke.csproj' -c Release -- "$localServerQa\data" "$localServerQa\publish" "$localServerQa\images"
```

To test all web and database engines, run **Install components** in the app, close it, and copy its `components` folder into the separate smoke-test `data` folder. Rerun the smoke command with `--with-servers` at the end.

Before release, test the same `Setup.exe` in clean Windows 10 and Windows 11 x64 guests. On each OS, run `Packaging\Test-Setup.ps1` from an interactive, elevated x64 PowerShell session with `-SetupPath`, a fresh `-ResultsDirectory`, and `-DisposableGuest`. Use `-RuntimeScenario Missing` on an online guest without .NET Desktop Runtime 10 and `-RuntimeScenario Installed` on a clean guest with compatible Microsoft runtimes. The installer test checks that **phpMyAdmin** is available on first launch. For the full installer, run the installed-runtime scenario with networking disabled and add `-VerifyBundledComponents` to check offline extraction. [Installer verification script](Packaging/Test-Setup.ps1)

The bundled packages include their upstream license files. The third-party notices list the licenses and corresponding source downloads for both database engines and phpMyAdmin. [Third-party notices](Packaging/THIRD-PARTY-NOTICES.txt) · [MariaDB source](https://archive.mariadb.org/mariadb-11.4.14/source/mariadb-11.4.14.tar.gz) · [MySQL source](https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-8.4.13.1.tar.gz) · [phpMyAdmin source](https://files.phpmyadmin.net/phpMyAdmin/5.2.3/phpMyAdmin-5.2.3-source.tar.xz)
