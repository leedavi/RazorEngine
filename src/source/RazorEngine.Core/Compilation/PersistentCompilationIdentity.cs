using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using RazorEngine.Compilation.ReferenceResolver;

namespace RazorEngine.Compilation
{
    internal static class PersistentCompilationIdentity
    {
        internal static readonly System.Diagnostics.TraceSource Diagnostics =
            new System.Diagnostics.TraceSource("RazorEngine.PersistentCache", System.Diagnostics.SourceLevels.Off);

        internal static string CreateSlot(string templatePath, string templateKey, Type modelType, Type baseType)
        {
            var labelSource = string.IsNullOrEmpty(templatePath) ? templateKey : Path.GetFileName(templatePath);
            var label = new string(labelSource.Take(20).Select(c =>
                (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'
                    ? c : '_').ToArray());
            if (string.IsNullOrEmpty(label))
                label = "template";
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8))
            {
                writer.Write("RazorEngine template slot v1");
                writer.Write(templatePath ?? string.Empty);
                writer.Write(templateKey ?? string.Empty);
                writer.Write(modelType.AssemblyQualifiedName);
                writer.Write(baseType.AssemblyQualifiedName);
                writer.Flush();
                buffer.Position = 0;
                using (var sha = SHA256.Create())
                    return label + "--" + BitConverter.ToString(sha.ComputeHash(buffer)).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        internal static string Create(string source, string templatePath, string templateKey, Type modelType, Type baseType,
            IEnumerable<CompilerReference> references)
        {
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8))
            {
                writer.Write("RazorEngine persistent compilation v2");
                writer.Write(source);
                writer.Write(templatePath ?? string.Empty);
                writer.Write(templateKey ?? string.Empty);
                writer.Write(modelType.AssemblyQualifiedName);
                writer.Write(baseType.AssemblyQualifiedName);
                writer.Write(Environment.Version.ToString());
                writer.Write(Environment.Is64BitProcess);
                var compilerAssemblies = new[]
                {
                    typeof(PersistentCompilationIdentity).Assembly,
                    typeof(Microsoft.CodeAnalysis.Compilation).Assembly,
                    typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly,
                    typeof(Microsoft.AspNetCore.Razor.RazorTemplateEngine).Assembly
                };
                foreach (var assembly in compilerAssemblies)
                    WriteFile(writer, assembly.Location);
                var referenceFiles = references.Select(reference => reference.GetFile())
                    .Select(path => new { Name = Path.GetFileName(path), Fingerprint = GetFileFingerprint(path) })
                    .OrderBy(item => item.Fingerprint, StringComparer.Ordinal).ToArray();
                writer.Write(referenceFiles.Length);
                foreach (var item in referenceFiles)
                    writer.Write(item.Fingerprint);
                writer.Flush();
                buffer.Position = 0;
                string identity;
                using (var sha = SHA256.Create())
                    identity = BitConverter.ToString(sha.ComputeHash(buffer)).Replace("-", string.Empty).ToLowerInvariant();
                if (Diagnostics.Switch.ShouldTrace(System.Diagnostics.TraceEventType.Verbose))
                {
                    string sourceFingerprint;
                    using (var sha = SHA256.Create())
                        sourceFingerprint = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(source))).Replace("-", string.Empty);
                    Diagnostics.TraceEvent(System.Diagnostics.TraceEventType.Verbose, 0,
                        "Identity {0}; generated source SHA-256 {1}; {2} references.", identity, sourceFingerprint, referenceFiles.Length);
                    foreach (var item in referenceFiles)
                        Diagnostics.TraceEvent(System.Diagnostics.TraceEventType.Verbose, 0,
                            "Identity {0}; reference {1}; SHA-256 {2}.", identity, item.Name, item.Fingerprint);
                    Diagnostics.Flush();
                }
                return identity;
            }
        }

        private static void WriteFile(BinaryWriter writer, string path)
        {
            writer.Write(GetFileFingerprint(path));
        }

        private static string GetFileFingerprint(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
        }
    }
}
