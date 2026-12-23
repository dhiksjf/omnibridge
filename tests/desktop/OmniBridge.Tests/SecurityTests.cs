using System.Security.Cryptography;
using System.Text;
using OmniBridge.Core.Models;
using OmniBridge.Core.Security;

namespace OmniBridge.Tests;

public static class SecurityTests
{
    public static void Register()
    {
        // ------------------------------------------------------------ PathGuard
        T.Run("pathguard: relative path resolves inside workspace", () =>
        {
            var ws = T.TempDir("pg-ws");
            try
            {
                var r = PathGuard.Resolve(ws, "src/app.cs");
                T.True(r.InsideWorkspace, "inside workspace");
                T.Equal("src/app.cs", r.Display, "display");
                T.False(r.IsSensitive, "not sensitive");
            }
            finally { T.TryDelete(ws); }
        });

        T.Run("pathguard: parent traversal escapes workspace", () =>
        {
            var ws = T.TempDir("pg-ws");
            try
            {
                var r = PathGuard.Resolve(ws, "../outside.txt");
                T.False(r.InsideWorkspace, "must be outside");
                var nested = PathGuard.Resolve(ws, "a/b/../../../outside.txt");
                T.False(nested.InsideWorkspace, "nested traversal must be outside");
            }
            finally { T.TryDelete(ws); }
        });

        T.Run("pathguard: sibling prefix is not inside workspace", () =>
        {
            var ws = T.TempDir("pg-ws");
            try
            {
                var sibling = ws + "2";
                T.False(PathGuard.IsInside(ws, Path.Combine(sibling, "file.txt")), "prefix confusion");
                T.True(PathGuard.IsInside(ws, Path.Combine(ws, "file.txt")), "direct child");
                T.True(PathGuard.IsInside(ws, ws), "root itself");
                T.False(PathGuard.IsInside(ws, ws.ToUpperInvariant() == ws ? ws + "-x" : ws + "x"), "name extension");
            }
            finally { T.TryDelete(ws); }
        });

        T.Run("pathguard: absolute path inside workspace accepted", () =>
        {
            var ws = T.TempDir("pg-ws");
            try
            {
                var r = PathGuard.Resolve(ws, Path.Combine(ws, "sub", "..", "x.txt"));
                T.True(r.InsideWorkspace, "inside");
                T.Equal("x.txt", r.Display, "normalised display");
            }
            finally { T.TryDelete(ws); }
        });

        T.Run("pathguard: sensitive patterns", () =>
        {
            T.True(PathGuard.IsSensitivePath(@"C:\ws\.env"), ".env");
            T.True(PathGuard.IsSensitivePath(@"C:\ws\.env.local"), ".env.local");
            T.True(PathGuard.IsSensitivePath(@"C:\ws\keys\server.pem"), ".pem");
            T.True(PathGuard.IsSensitivePath(@"C:\ws\certs\cert.pfx"), ".pfx");
            T.True(PathGuard.IsSensitivePath(@"C:\ws\id_rsa"), "id_rsa");
            T.True(PathGuard.IsSensitivePath(@"C:\ws\credentials.json"), "credentials*");
            T.True(PathGuard.IsSensitivePath(@"C:\ws\sub\.npmrc"), ".npmrc");
            T.False(PathGuard.IsSensitivePath(@"C:\ws\src\program.cs"), "program.cs");
            T.False(PathGuard.IsSensitivePath(@"C:\ws\docs\environment.md"), "environment.md");
            T.False(PathGuard.IsSensitivePath(@"C:\ws\mykeyboard.txt"), "mykeyboard.txt");
        });

        T.Run("pathguard: NUL byte rejected", () =>
        {
            var ws = T.TempDir("pg-ws");
            try
            {
                var ex = T.Throws<OperationException>(() => PathGuard.Resolve(ws, "bad\0name"), "NUL path");
                T.Equal("INVALID_PATH", ex.Code, "code");
            }
            finally { T.TryDelete(ws); }
        });

        // ------------------------------------------------------------ Catalog / permissions
        T.Run("catalog: 23 tools and 11 categories, every tool maps to a category", () =>
        {
            T.Equal(23, Catalog.Tools.Count, "tool count");
            T.Equal(11, Catalog.Categories.Count, "category count");
            var names = Catalog.Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var expected in new[]
                     {
                         "fs.list", "fs.stat", "fs.read", "fs.search", "fs.write", "fs.edit", "fs.mkdir", "fs.rename", "fs.copy",
                         "fs.move", "fs.delete", "project.report", "dev.inspect", "dev.logs", "dev.tools", "build.run", "test.run",
                         "terminal.exec", "terminal.open", "app.list", "app.focus", "app.launch", "app.open",
                     })
            {
                T.True(names.Contains(expected), "catalog contains " + expected);
            }
            foreach (var tool in Catalog.Tools)
            {
                T.NotNull(Catalog.Category(tool.Category), $"category for {tool.Name}");
                T.True(tool.Level is >= 1 and <= 3, $"level in range for {tool.Name}");
            }
        });

        T.Run("permission policy: level 1 allowed, level 2 allowed with approval level", () =>
        {
            var cfg = new AppConfig { Permissions = Catalog.DefaultPermissions() };
            var d1 = PermissionPolicy.Check("file_read", 1, cfg);
            T.True(d1.Allowed, "file_read allowed");
            T.Equal(1, d1.Level, "level");
            var d2 = PermissionPolicy.Check("file_edit", 2, cfg);
            T.True(d2.Allowed, "file_edit allowed");
            T.Equal(2, d2.Level, "level");
        });

        T.Run("permission policy: level-3 categories always refused even when forced enabled", () =>
        {
            var cfg = new AppConfig { Permissions = Catalog.DefaultPermissions() };
            cfg.Permissions["installation"] = true;
            cfg.Permissions["system_config"] = true;
            var a = PermissionPolicy.Check("installation", 1, cfg);
            T.False(a.Allowed, "installation refused");
            T.Equal("RESTRICTED_OPERATION", a.DenyCode, "code");
            var b = PermissionPolicy.Check("system_config", 1, cfg);
            T.False(b.Allowed, "system_config refused");
            T.Equal("RESTRICTED_OPERATION", b.DenyCode, "code");
            var c = PermissionPolicy.Check("file_read", 3, cfg);
            T.False(c.Allowed, "any level-3 request refused");
            T.Equal("RESTRICTED_OPERATION", c.DenyCode, "code");
            var cat = Catalog.Category("installation")!;
            T.False(PermissionPolicy.IsEnabled(cfg, cat), "IsEnabled false for level 3");
        });

        T.Run("permission policy: disabled category refuses its operations", () =>
        {
            var cfg = new AppConfig { Permissions = Catalog.DefaultPermissions() };
            cfg.Permissions["file_read"] = false;
            var d = PermissionPolicy.Check("file_read", 1, cfg);
            T.False(d.Allowed, "refused");
            T.Equal("PERMISSION_DENIED", d.DenyCode, "code");
            var unknown = PermissionPolicy.Check("does_not_exist", 1, cfg);
            T.Equal("UNKNOWN_OPERATION", unknown.DenyCode, "unknown category");
        });

        T.Run("permission policy: snapshot shape {enabled, level} for every category", () =>
        {
            var cfg = new AppConfig { Permissions = Catalog.DefaultPermissions() };
            var snap = PermissionPolicy.Snapshot(cfg);
            T.Equal(11, snap.Count, "categories in snapshot");
            var install = (Dictionary<string, object>)snap["installation"];
            T.Equal(false, (bool)install["enabled"], "installation disabled");
            T.Equal(3, (int)install["level"], "installation level 3");
            var read = (Dictionary<string, object>)snap["file_read"];
            T.Equal(true, (bool)read["enabled"], "file_read enabled");
            T.Equal(1, (int)read["level"], "file_read level 1");
        });

        // ------------------------------------------------------------ config store
        T.Run("config store: normalises permissions and never persists level-3 enabled", () =>
        {
            var dir = T.TempDir("cfg");
            try
            {
                File.WriteAllText(Path.Combine(dir, "config.json"),
                    """{"relay_url":"https://relay.example.com","workspace_path":"C:\\ws","permissions":{"installation":true,"system_config":true,"file_read":false}}""");
                var store = new ConfigStore(dir);
                T.Equal("https://relay.example.com", store.Config.RelayUrl, "relay");
                T.Equal(false, store.Config.Permissions["installation"], "installation forced off");
                T.Equal(false, store.Config.Permissions["system_config"], "system_config forced off");
                T.Equal(false, store.Config.Permissions["file_read"], "explicit disable preserved");
                T.Equal(true, store.Config.Permissions["file_create"], "default filled in");
                store.Update(c => c.DeviceName = "Desk-PC");
                var reloaded = new ConfigStore(dir);
                T.Equal("Desk-PC", reloaded.Config.DeviceName, "persisted");
                T.Equal(false, reloaded.Config.Permissions["installation"], "still off after save");
            }
            finally { T.TryDelete(dir); }
        });

        T.Run("config store: corrupt config falls back to defaults", () =>
        {
            var dir = T.TempDir("cfg");
            try
            {
                File.WriteAllText(Path.Combine(dir, "config.json"), "{not json!!");
                var store = new ConfigStore(dir);
                T.Equal("", store.Config.RelayUrl, "fallback relay");
                T.True(store.Config.MinimizeToTray, "default tray");
            }
            finally { T.TryDelete(dir); }
        });

        T.Run("relay url: normalisation and scheme rules", () =>
        {
            T.True(RelayUrl.TryNormalize("omnibridge-relay.koyeb.app", out var h1, out var w1, out _), "bare host");
            T.Equal("https://omnibridge-relay.koyeb.app", h1, "https added");
            T.Equal("wss://omnibridge-relay.koyeb.app/ws/device", w1, "ws url");
            T.True(RelayUrl.TryNormalize("http://localhost:8787/", out var h2, out var w2, out _), "localhost http");
            T.Equal("http://localhost:8787", h2, "trim slash");
            T.Equal("ws://localhost:8787/ws/device", w2, "ws local");
            T.False(RelayUrl.TryNormalize("http://example.com", out _, out _, out var err1), "plain http remote refused");
            T.True(err1.Length > 0, "error message");
            T.False(RelayUrl.TryNormalize("ftp://example.com", out _, out _, out _), "ftp refused");
            T.False(RelayUrl.TryNormalize("https://example.com/?x=1", out _, out _, out _), "query refused");
            T.False(RelayUrl.TryNormalize("", out _, out _, out _), "empty refused");
        });

        // ------------------------------------------------------------ DPAPI / identity
        T.Run("dpapi: protect/unprotect roundtrip, wrong entropy fails", () =>
        {
            var plain = Encoding.UTF8.GetBytes("secret value \u00e9\u00e8 123");
            var cipher = Dpapi.Protect(plain, "OmniBridge.Test.v1");
            T.False(cipher.SequenceEqual(plain), "ciphertext differs from plaintext");
            var back = Dpapi.Unprotect(cipher, "OmniBridge.Test.v1");
            T.True(back.SequenceEqual(plain), "roundtrip");
            T.Throws<CryptographicException>(() => Dpapi.Unprotect(cipher, "other-entropy"), "wrong entropy");
        });

        T.Run("identity store: DPAPI-protected at rest, survives reload, quarantines corruption", () =>
        {
            var dir = T.TempDir("id");
            try
            {
                var store = new IdentityStore(dir);
                T.False(store.HasIdentity, "no identity initially");
                var id = store.LoadOrCreate();
                T.True(Guid.TryParse(id.DeviceId, out _), "uuid device id");
                T.True(id.LocalKey.Length >= 43, "256-bit key");
                var raw = File.ReadAllBytes(store.FilePath);
                var rawText = Encoding.UTF8.GetString(raw);
                T.False(rawText.Contains(id.DeviceId, StringComparison.Ordinal), "device id not stored in clear");
                T.False(rawText.Contains(id.LocalKey, StringComparison.Ordinal), "local key not stored in clear");
                T.Equal(32, Convert.FromBase64String(id.LocalKey.Replace('-', '+').Replace('_', '/').PadRight(44, '=')).Length, "32 bytes key");

                store.Update(x => x.DeviceToken = "tok_test_123");
                var reloaded = new IdentityStore(dir);
                T.True(reloaded.HasIdentity, "reloaded");
                T.Equal(id.DeviceId, reloaded.Current!.DeviceId, "same device id");
                T.Equal("tok_test_123", reloaded.Current.DeviceToken, "token persisted");
                T.Equal(CryptoUtil.EnrollmentHash(id.LocalKey), CryptoUtil.EnrollmentHash(reloaded.Current.LocalKey), "enrollment hash stable");
                T.True(CryptoUtil.EnrollmentHash(id.LocalKey).Length == 64, "sha256 hex");

                // Corrupt the file: store must quarantine it and start fresh.
                File.WriteAllBytes(reloaded.FilePath, [1, 2, 3, 4, 5, 6, 7, 8]);
                var afterCorrupt = new IdentityStore(dir);
                T.False(afterCorrupt.HasIdentity, "corrupt identity rejected");
                T.True(Directory.GetFiles(dir, "identity.bin.unreadable-*.bak").Length == 1, "corrupt file quarantined");
                var fresh = afterCorrupt.LoadOrCreate();
                T.False(fresh.DeviceId == id.DeviceId, "fresh identity differs");
            }
            finally { T.TryDelete(dir); }
        });

        // ------------------------------------------------------------ audit log
        T.Run("audit log: appends JSON lines and reads newest first", () =>
        {
            var dir = T.TempDir("audit");
            try
            {
                var log = new AuditLog(dir);
                log.Write("task.received", new { task_id = "t1", operation = "fs.read" });
                log.Write("approval.approved", new { task_id = "t1" });
                log.Write("task.completed", new { task_id = "t1", duration_ms = 12 });
                var entries = log.ReadRecent(2);
                T.Equal(2, entries.Count, "max respected");
                T.Equal("task.completed", entries[0].Event, "newest first");
                T.Equal("approval.approved", entries[1].Event, "second newest");
                T.NotNull(entries[0].Detail, "detail present");
                var all = log.ReadRecent(10);
                T.Equal(3, all.Count, "all entries");
            }
            finally { T.TryDelete(dir); }
        });
    }
}
