using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace WSAppBak.Services
{
    /// <summary>
    /// GDK / Store 清单改写。
    ///
    /// 关键约束（实测）：必须使用最小字符串级改动，保留原有命名空间前缀（uap:/rescap:...）、
    /// IgnorableNamespaces 与注释。用 XML DOM 整树重序列化会把前缀改成 ns2:/ns3:，
    /// 破坏 IgnorableNamespaces 一致性，导致 MakeAppx 报 0x80080204。
    /// </summary>
    public class ManifestSanitizerService
    {
        // 权威来源：UapManifestSchema.xsd 的 uap:CT_VisualElements（无 attributeGroup / anyAttribute）。
        // 任何不在此白名单的属性（典型如 ForegroundText，来自 GDK MicrosoftGame.config 的 ShellVisuals）
        // 都是 GDK 混入的非法属性，MakeAppx 会拒绝。
        private static readonly HashSet<string> VisualElementsAllowedAttributes = new(StringComparer.Ordinal)
        {
            "DisplayName", "Description", "BackgroundColor",
            "Square150x150Logo", "Square44x44Logo", "AppListEntry"
        };

        public sealed class Options
        {
            public bool RemoveGdkOnlyAttributes { get; set; }
            public string CustomPackageName { get; set; }
            public string EntryExecutable { get; set; }
            public bool RemoveAppLicensing { get; set; }
        }

        /// <summary>
        /// 改写工作目录中的 AppxManifest.xml（及可选的 MicrosoftGame.config），
        /// 返回生效后的 Identity Name（供输出包校验使用）。
        /// </summary>
        public string Sanitize(string workingDirectory, Options options)
        {
            if (options == null) options = new Options();
            var manifestPath = Path.Combine(workingDirectory, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
                throw new FileNotFoundException("AppxManifest.xml not found.", manifestPath);

            var text = File.ReadAllText(manifestPath);
            var originalName = ExtractIdentityName(text);
            var effectiveName = originalName;

            if (options.RemoveGdkOnlyAttributes)
                text = RemoveIllegalVisualElementsAttributes(text);

            if (!string.IsNullOrWhiteSpace(options.CustomPackageName))
            {
                effectiveName = options.CustomPackageName.Trim();
                text = ReplaceIdentityName(text, effectiveName);
                SyncGameConfigIdentity(workingDirectory, effectiveName);
            }

            if (!string.IsNullOrWhiteSpace(options.EntryExecutable))
                text = ReplaceApplicationExecutable(text, options.EntryExecutable.Trim());

            if (options.RemoveAppLicensing)
                text = RemoveAppLicensingCapability(text);

            File.WriteAllText(manifestPath, text);
            return effectiveName;
        }

        public static string ExtractIdentityName(string manifest)
        {
            var m = Regex.Match(manifest, @"<Identity\b[^>]*\bName=""([^""]+)""", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>
        /// 基于工作目录中的清单 Identity Name 生成不撞车的备份名（&lt;原 Name&gt;.Backup）。
        /// 取不到清单时退回 fallback。
        /// </summary>
        public static string BackupNameFor(string workingDirectory, string fallback)
        {
            try
            {
                var manifestPath = Path.Combine(workingDirectory, "AppxManifest.xml");
                if (File.Exists(manifestPath))
                {
                    var current = ExtractIdentityName(File.ReadAllText(manifestPath));
                    if (!string.IsNullOrWhiteSpace(current))
                        return current + ".Backup";
                }
            }
            catch { }
            return (fallback ?? "Package") + ".Backup";
        }

        /// <summary>
        /// 删除 uap:VisualElements 起始标签中不在白名单内的属性（如 ForegroundText）。
        /// 只改这一个标签，不动其它任何内容。
        /// </summary>
        public static string RemoveIllegalVisualElementsAttributes(string manifest)
        {
            return Regex.Replace(manifest, @"<uap:VisualElements\b[^>]*>", m =>
            {
                var tag = m.Value;
                // 逐个移除非法属性，保留属性的原始写法与顺序
                tag = Regex.Replace(tag, @"\s+([A-Za-z_][\w:.-]*)\s*=\s*""[^""]*""", attr =>
                {
                    var name = attr.Groups[1].Value;
                    var local = name.Contains(':') ? name.Substring(name.IndexOf(':') + 1) : name;
                    return VisualElementsAllowedAttributes.Contains(local) ? attr.Value : string.Empty;
                });
                return tag;
            }, RegexOptions.IgnoreCase);
        }

        public static string ReplaceIdentityName(string manifest, string newName)
        {
            return Regex.Replace(manifest, @"(<Identity\b[^>]*\bName="")[^""]+("")",
                m => m.Groups[1].Value + newName + m.Groups[2].Value,
                RegexOptions.IgnoreCase);
        }

        public static string ReplaceApplicationExecutable(string manifest, string exe)
        {
            return Regex.Replace(manifest, @"(<Application\b[^>]*\bExecutable="")[^""]+("")",
                m => m.Groups[1].Value + exe + m.Groups[2].Value,
                RegexOptions.IgnoreCase);
        }

        public static string RemoveAppLicensingCapability(string manifest)
        {
            return Regex.Replace(manifest, @"\s*<(?:rescap:)?Capability\b[^>]*\bName=""appLicensing""[^>]*/>\r?\n?",
                string.Empty, RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// 同步 MicrosoftGame.config 中 Game/Identity 的 Name，避免 GDK launcher 身份不一致。
        /// </summary>
        private static void SyncGameConfigIdentity(string workingDirectory, string newName)
        {
            var configPath = Path.Combine(workingDirectory, "MicrosoftGame.config");
            if (!File.Exists(configPath)) return;
            var config = File.ReadAllText(configPath);
            // 仅替换 <Identity> 元素内的 Name，避免误伤其它 Name 属性
            var updated = Regex.Replace(config, @"(<Identity\b[^>]*\bName="")[^""]+("")",
                m => m.Groups[1].Value + newName + m.Groups[2].Value,
                RegexOptions.IgnoreCase);
            if (!ReferenceEquals(updated, config))
                File.WriteAllText(configPath, updated);
        }
    }
}
