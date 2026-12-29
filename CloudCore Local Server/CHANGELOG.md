# Changelog

## 1.3.1

- Make the **phpMyAdmin** button available on an idle dashboard, including before components are installed.
- Prepare only the missing PHP, selected database, and phpMyAdmin packages when opening phpMyAdmin. The full installer supplies them offline, and the smaller installer downloads missing packages over HTTPS.
- Start the selected database if needed and open the browser sign-in page in the same action.

## 1.3.0

- Open phpMyAdmin directly from the dashboard once its components are installed. The button starts the selected database if needed.
- Use `http://localhost/phpmyadmin` on the host PC when local port 80 is available, or open the local alias on the running project's web port.
- Enable **Network access** in Apache or Nginx to serve the project website to other devices over IPv4. phpMyAdmin and database access remain local.

## 1.2.0

- Open phpMyAdmin 5.2.3 from the dashboard to manage the running MariaDB or MySQL database in a browser.
- Sign in with the database password using cookie authentication. phpMyAdmin runs on its own local HTTP port, and the SQL console is still available.
- Include the verified phpMyAdmin archive in the full `Setup.exe` for offline extraction.

## 1.1.2

- Accept HTTP port 80 and other valid TCP ports from 1 to 65535.
- Validate each service's own port independently. Report conflicts when a port is already in use.

## 1.1.1

- Set `C:\ccserver` as the default folder for fresh installations.
- Use `C:\ccserver\www` as the initial project folder for fresh profiles with the default installation. All three web engines use the selected project folder.
- Preserve the `www` directory, projects, preferences, and database files on uninstall. In-place updates use the registered installation folder.

## 1.1.0

- Choose Apache 2.4.71 or Nginx 1.30.8 with PHP FastCGI, or use PHP's built-in server.
- Choose MySQL Community 8.4.13.1 or MariaDB 11.4.14. Each database has its own data directory, generated password, and port setting. The default ports are 3308 for MySQL and 3307 for MariaDB.
- Install all five verified server packages from the full `Setup.exe` and extract them offline on first use. The smaller build retrieves missing archives over HTTPS.

## 1.0.0

- Start and stop PHP 8.4.28 and MariaDB 11.4.14 independently on configurable loopback ports.
- Choose a project directory, open it in File Explorer, or open the running PHP site in your browser.
- Keep MariaDB data across restarts, open the SQL console, and copy the generated local database password.
- Check server messages in Activity and publisher information in About.
- Install or update with `Setup.exe`. Setup retrieves missing Microsoft prerequisites and the app verifies the PHP and MariaDB packages before unpacking them.

The installation and usage guide covers requirements, first-run setup, and PHP web server limitations. [README](README.md)
