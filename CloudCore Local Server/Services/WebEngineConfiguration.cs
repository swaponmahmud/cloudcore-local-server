using System.IO;

namespace CloudCoreLocalServer.Services;

internal sealed record WebEngineConfiguration(string Text, string[] Arguments, string? ErrorLog = null)
{
    internal const string DirectoryName = "web-engine";

    internal static WebEngineConfiguration Apache(
        string engineRoot, string documentRoot, string stateDirectory, string configurationFile,
        string webPort, string fastCgiPort, string healthPath, bool allowNetworkAccess, string? phpMyAdminShortcut)
    {
        string errorLog = Path.Combine(stateDirectory, "apache-error.log");
        string fallback = File.Exists(Path.Combine(documentRoot, "index.php")) ? "FallbackResource /index.php" : "";
        string bindAddress = BindAddress(allowNetworkAccess);
        string shortcutRules = phpMyAdminShortcut is null ? "" : $$"""
            RewriteCond %{CONN_REMOTE_ADDR} "!^127[.]0[.]0[.]1$" [OR]
            RewriteCond %{HTTP_HOST} "!{{HostPattern(webPort, false)}}" [NC]
            RewriteRule "^/?phpmyadmin/?$" "-" [R=404,END]
            RewriteRule "^/?phpmyadmin/?$" "{{phpMyAdminShortcut}}" [R=302,END,QSD]
            """;
        string configuration = $$$"""
            ServerRoot "{{{ForwardSlashes(engineRoot)}}}"
            DefaultRuntimeDir "{{{ForwardSlashes(stateDirectory)}}}"
            Listen {{{bindAddress}}}:{{{webPort}}}
            ServerName 127.0.0.1:{{{webPort}}}
            PidFile "{{{StatePath(stateDirectory, "apache.pid")}}}"
            ErrorLog "{{{ForwardSlashes(errorLog)}}}"
            LogLevel warn
            ServerTokens Prod
            ServerSignature Off

            LoadModule authz_core_module modules/mod_authz_core.so
            LoadModule dir_module modules/mod_dir.so
            LoadModule mime_module modules/mod_mime.so
            LoadModule alias_module modules/mod_alias.so
            LoadModule rewrite_module modules/mod_rewrite.so
            LoadModule proxy_module modules/mod_proxy.so
            LoadModule proxy_fcgi_module modules/mod_proxy_fcgi.so
            TypesConfig conf/mime.types
            DirectoryIndex index.php index.html
            ProxyRequests Off
            ProxyFCGIBackendType GENERIC
            ProxyFCGISetEnvIf true !HTTP_PROXY
            ProxyFCGISetEnvIf "reqenv('SCRIPT_FILENAME') =~ m#^/([A-Za-z]:/.*)$#" SCRIPT_FILENAME "$1"

            RewriteEngine On
            {{{shortcutRules}}}
            RewriteCond %{CONN_REMOTE_ADDR} "!^127[.]0[.]0[.]1$"
            RewriteRule "^{{{healthPath}}}$" "-" [R=404,END]
            RewriteCond %{HTTP_HOST} "!{{{HostPattern(webPort, allowNetworkAccess)}}}" [NC]
            RewriteRule "^" "-" [R=400,END]

            <Directory />
                Options None
                AllowOverride None
                Require all denied
            </Directory>
            DocumentRoot "{{{ForwardSlashes(documentRoot)}}}"
            <Directory "{{{ForwardSlashes(documentRoot)}}}">
                Options FollowSymLinks
                AllowOverride None
                AllowOverrideList "<IfModule" RewriteEngine RewriteBase RewriteCond RewriteRule
                Require all granted
                CGIPassAuth On
                {{{fallback}}}
            </Directory>

            Alias "{{{healthPath}}}" "{{{StatePath(stateDirectory, "health.php")}}}"
            <Directory "{{{ForwardSlashes(stateDirectory)}}}">
                Options None
                AllowOverride None
                Require all granted
            </Directory>
            <FilesMatch "^\.">
                Require all denied
            </FilesMatch>
            <LocationMatch "(^|/)\.">
                Require all denied
            </LocationMatch>
            <FilesMatch "(?i)\.php$">
                SetHandler "proxy:fcgi://127.0.0.1:{{{fastCgiPort}}}/"
            </FilesMatch>
            """;
        return new WebEngineConfiguration(configuration, ["-X", "-d", engineRoot, "-f", configurationFile], errorLog);
    }

    internal static WebEngineConfiguration Nginx(
        string engineRoot, string documentRoot, string stateDirectory, string configurationFile,
        string webPort, string fastCgiPort, string healthPath, bool allowNetworkAccess, string? phpMyAdminShortcut)
    {
        string fallback = File.Exists(Path.Combine(documentRoot, "index.php")) ? "/index.php?$query_string" : "=404";
        string parameterFile = StatePath(engineRoot, "conf/fastcgi_params");
        string bindAddress = BindAddress(allowNetworkAccess);
        const string shortcutLocationPattern = "^/phpmyadmin/?$";
        string shortcutPeerMap = phpMyAdminShortcut is null ? "" : """
            map "$remote_addr:$uri" $cloudcore_remote_admin {
                default 0;
                ~^127[.]0[.]0[.]1:/phpmyadmin/?$ 0;
                ~:/phpmyadmin/?$ 1;
            }
            """;
        string shortcutPeerGuard = phpMyAdminShortcut is null ? "" : """
            if ($cloudcore_remote_admin) {
                return 404;
            }
            """;
        string shortcutLocation = phpMyAdminShortcut is null ? "" : $$"""
            location ~ {{shortcutLocationPattern}} {
                if ($remote_addr != 127.0.0.1) {
                    return 404;
                }
                if ($http_host !~* "{{HostPattern(webPort, false)}}") {
                    return 404;
                }
                return 302 {{phpMyAdminShortcut}};
            }
            """;
        string configuration = $$$"""
            daemon off;
            master_process off;
            worker_processes 1;
            error_log stderr warn;
            pid "{{{StatePath(stateDirectory, "nginx.pid")}}}";
            events {
                worker_connections 128;
            }
            http {
                include "{{{StatePath(engineRoot, "conf/mime.types")}}}";
                default_type application/octet-stream;
                access_log off;
                server_tokens off;
                client_body_temp_path "{{{StatePath(stateDirectory, "client_body_temp")}}}";
                proxy_temp_path "{{{StatePath(stateDirectory, "proxy_temp")}}}";
                fastcgi_temp_path "{{{StatePath(stateDirectory, "fastcgi_temp")}}}";
                uwsgi_temp_path "{{{StatePath(stateDirectory, "uwsgi_temp")}}}";
                scgi_temp_path "{{{StatePath(stateDirectory, "scgi_temp")}}}";

                {{{shortcutPeerMap}}}
                server {
                    listen {{{bindAddress}}}:{{{webPort}}};
                    root "{{{ForwardSlashes(documentRoot)}}}";
                    index index.php index.html;
                    autoindex off;
                    client_max_body_size 32m;

                    {{{shortcutPeerGuard}}}
                    if ($http_host !~* "{{{HostPattern(webPort, allowNetworkAccess)}}}") {
                        return 400;
                    }
                    {{{shortcutLocation}}}
                    location = {{{healthPath}}} {
                        if ($remote_addr != 127.0.0.1) {
                            return 404;
                        }
                        include "{{{parameterFile}}}";
                        fastcgi_param SCRIPT_FILENAME "{{{StatePath(stateDirectory, "health.php")}}}";
                        fastcgi_param HTTP_PROXY "";
                        fastcgi_pass 127.0.0.1:{{{fastCgiPort}}};
                    }
                    location ~ (^|/)[.] {
                        return 404;
                    }
                    location ~* [.]php$ {
                        try_files $uri =404;
                        include "{{{parameterFile}}}";
                        fastcgi_param SCRIPT_FILENAME $document_root$fastcgi_script_name;
                        fastcgi_param HTTP_PROXY "";
                        fastcgi_pass 127.0.0.1:{{{fastCgiPort}}};
                    }
                    location / {
                        try_files $uri $uri/ {{{fallback}}};
                    }
                }
            }
            """;
        // Windows nginx receives command-line arguments in the active code page.
        // Resolve the ASCII config name under the Unicode working directory set by the launcher.
        return new WebEngineConfiguration(configuration, ["-p", "./", "-c", Path.GetFileName(configurationFile), "-e", "stderr"]);
    }

    private static string BindAddress(bool allowNetworkAccess) => allowNetworkAccess ? "0.0.0.0" : "127.0.0.1";

    private static string HostPattern(string port, bool allowNetworkAccess)
    {
        if (!allowNetworkAccess)
        {
            const string localHosts = "(127[.]0[.]0[.]1|localhost)";
            return port == "80" ? $"^{localHosts}(:80)?$" : $"^{localHosts}:{port}$";
        }

        const string octet = "(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])";
        const string tcpPort = "(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5])";
        string address = $"{octet}[.]{octet}[.]{octet}[.]{octet}";
        return $"^(?:localhost(?::{port})?|{address}(?::{tcpPort})?)$";
    }

    private static string StatePath(string root, string relative) => ForwardSlashes(Path.Combine(root, relative));

    private static string ForwardSlashes(string path) => path.Replace('\\', '/');
}
