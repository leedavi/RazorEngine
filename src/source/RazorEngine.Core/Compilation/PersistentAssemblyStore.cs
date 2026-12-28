using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RazorEngine.Compilation
{
    internal sealed class PersistentAssemblyStore
    {
        private const int Version = 2;
        private const int ChecksumLength = 32;
        private const int MaxPayloadLength = 128 * 1024 * 1024;
        private const int MaxFingerprintLength = 4096;
        private const int MaxSlotLength = 40 + 2 + 64;
        private const int FooterInfoLength = sizeof(long) + sizeof(int) + sizeof(int) + sizeof(int) + 8;
        private const int FooterLength = ChecksumLength + FooterInfoLength;
        private const int LockTimeoutMilliseconds = 30000;
        private const int RetentionDays = 30;
        private const int TemporaryRetentionHours = 24;
        private static readonly byte[] Magic = { 0x52, 0x45, 0x41, 0x53, 0x4d, 0x43, 0x48, 0x45 };
        private readonly string cachePath;

        internal PersistentAssemblyStore(string rootPath)
        {
            if (rootPath == null)
                throw new ArgumentNullException("rootPath");
            if (rootPath.Length == 0)
                throw new ArgumentException("The root path must not be empty.", "rootPath");

            cachePath = Path.GetFullPath(Path.Combine(rootPath, "Cache"));
        }

        internal byte[] TryRead(string slot, string fingerprint)
        {
            string key = ValidateIdentity(slot);
            byte[] expectedFingerprint = ValidateFingerprint(fingerprint);
            return WithLock(key, delegate
            {
                string path = Path.Combine(cachePath, key + ".dll");
                string storedSlot;
                byte[] storedFingerprint;
                byte[] bytes = ReadEntry(path, out storedSlot, out storedFingerprint);
                if (bytes == null)
                    return null;
                if (storedSlot != key || !EqualBytes(storedFingerprint, expectedFingerprint))
                {
                    Trace.TraceInformation("RazorEngine persistent cache inputs changed for slot {0}.", key);
                    return null;
                }
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return bytes;
            });
        }

        internal void Invalidate(string slot, byte[] expectedPe)
        {
            string key = ValidateIdentity(slot);
            if (expectedPe == null)
                throw new ArgumentNullException("expectedPe");
            if (expectedPe.Length > MaxPayloadLength)
                throw new ArgumentOutOfRangeException("expectedPe");
            byte[] expected = (byte[])expectedPe.Clone();
            WithLock(key, delegate
            {
                string path = Path.Combine(cachePath, key + ".dll");
                string storedSlot;
                byte[] storedFingerprint;
                byte[] current = ReadEntry(path, out storedSlot, out storedFingerprint);
                if (current != null && storedSlot == key && EqualBytes(current, expected))
                    File.Delete(path);
                return true;
            });
        }

        internal void Write(string slot, string fingerprint, byte[] pe)
        {
            string key = ValidateIdentity(slot);
            byte[] fingerprintBytes = ValidateFingerprint(fingerprint);
            if (pe == null)
                throw new ArgumentNullException("pe");
            if (pe.Length > MaxPayloadLength)
                throw new ArgumentOutOfRangeException("pe", "The payload exceeds the maximum cache entry size.");
            byte[] payload = (byte[])pe.Clone();
            if (!IsDll(payload))
                throw new ArgumentException("The payload must be a PE DLL.", "pe");

            WithLock(key, delegate
            {
                Directory.CreateDirectory(cachePath);
                string target = Path.Combine(cachePath, key + ".dll");
                string temporary = Path.Combine(cachePath, key.Substring(key.Length - 64) + "." + Guid.NewGuid().ToString("N") + ".tmp");
                bool ownsTemporary = false;
                try
                {
                    byte[] slotBytes = System.Text.Encoding.ASCII.GetBytes(key);
                    byte[] info = CreateFooterInfo(payload.Length, slotBytes.Length, fingerprintBytes.Length);
                    byte[] checksum = ComputeChecksum(payload, slotBytes, fingerprintBytes, info);
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        ownsTemporary = true;
                        using (var writer = new BinaryWriter(stream))
                        {
                            writer.Write(payload);
                            writer.Write(slotBytes);
                            writer.Write(fingerprintBytes);
                            writer.Write(checksum);
                            writer.Write(info);
                            writer.Flush();
                            stream.Flush(true);
                        }
                    }

                    // This checks the CLR can inspect the staged PE with its trailing metadata.
                    try
                    {
                        AssemblyName.GetAssemblyName(temporary);
                    }
                    catch (BadImageFormatException ex)
                    {
                        throw new ArgumentException("The payload must be a managed assembly DLL.", "pe", ex);
                    }

                    if (File.Exists(target))
                        File.Replace(temporary, target, null);
                    else
                        File.Move(temporary, target);
                }
                finally
                {
                    if (ownsTemporary)
                        File.Delete(temporary);
                }
                return true;
            });
        }

        internal void CleanupStale()
        {
            string[] paths;
            try
            {
                paths = Directory.GetFiles(cachePath);
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (IOException ex)
            {
                Trace.TraceError("Persistent assembly cache cleanup failure: {0}", ex);
                throw;
            }
            catch (UnauthorizedAccessException ex)
            {
                Trace.TraceError("Persistent assembly cache cleanup failure: {0}", ex);
                throw;
            }

            DateTime now = DateTime.UtcNow;
            DateTime cutoff = now.AddDays(-RetentionDays);
            DateTime temporaryCutoff = now.AddHours(-TemporaryRetentionHours);
            foreach (string path in paths)
            {
                string name = Path.GetFileName(path);
                string key;
                bool isTemporary = name.EndsWith(".tmp", StringComparison.Ordinal);
                DateTime entryCutoff = cutoff;
                if (isTemporary)
                {
                    int separator = name.Length - 37;
                    Guid suffix;
                    if (separator != 64 || name[separator] != '.' ||
                        !Guid.TryParseExact(name.Substring(separator + 1, 32), "N", out suffix) ||
                        name.Substring(separator + 1, 32) != suffix.ToString("N"))
                        continue;
                    key = "staging--" + name.Substring(0, separator);
                    entryCutoff = temporaryCutoff;
                }
                else
                {
                    if (!name.EndsWith(".dll", StringComparison.Ordinal))
                        continue;
                    key = name.Substring(0, name.Length - 4);
                }

                try
                {
                    key = ValidateIdentity(key);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                WithLock(key, delegate
                {
                    if (File.GetLastWriteTimeUtc(path) < entryCutoff)
                        File.Delete(path);
                    return true;
                }, 0, false);
            }
        }

        private byte[] ReadEntry(string path, out string slot, out byte[] fingerprint)
        {
            slot = null;
            fingerprint = null;
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }

            byte[] result = null;
            bool corrupt = false;
            using (stream)
            using (var reader = new BinaryReader(stream))
            {
                try
                {
                    if (stream.Length < FooterLength ||
                        stream.Length > (long)MaxPayloadLength + MaxSlotLength + MaxFingerprintLength + FooterLength)
                    {
                        corrupt = true;
                    }
                    else
                    {
                        stream.Position = stream.Length - FooterLength;
                        byte[] checksum = reader.ReadBytes(ChecksumLength);
                        byte[] info = reader.ReadBytes(FooterInfoLength);
                        using (var infoStream = new MemoryStream(info, false))
                        using (var infoReader = new BinaryReader(infoStream))
                        {
                            long length = infoReader.ReadInt64();
                            int slotLength = infoReader.ReadInt32();
                            int fingerprintLength = infoReader.ReadInt32();
                            int version = infoReader.ReadInt32();
                            byte[] magic = infoReader.ReadBytes(Magic.Length);
                            if (!EqualBytes(magic, Magic) || version != Version || length <= 0 ||
                                length > MaxPayloadLength || slotLength < 67 || slotLength > MaxSlotLength ||
                                fingerprintLength <= 0 || fingerprintLength > MaxFingerprintLength ||
                                stream.Length != length + slotLength + fingerprintLength + FooterLength)
                            {
                                corrupt = true;
                            }
                            else
                            {
                                stream.Position = 0;
                                result = reader.ReadBytes((int)length);
                                byte[] slotBytes = reader.ReadBytes(slotLength);
                                fingerprint = reader.ReadBytes(fingerprintLength);
                                if (result.Length != length || slotBytes.Length != slotLength ||
                                    fingerprint.Length != fingerprintLength || !IsDll(result) ||
                                    !EqualBytes(checksum, ComputeChecksum(result, slotBytes, fingerprint, info)))
                                {
                                    corrupt = true;
                                }
                                else
                                {
                                    var encoding = new UTF8Encoding(false, true);
                                    slot = ValidateIdentity(encoding.GetString(slotBytes));
                                    encoding.GetString(fingerprint);
                                }
                            }
                        }
                    }
                }
                catch (EndOfStreamException)
                {
                    corrupt = true;
                }
                catch (ArgumentException)
                {
                    corrupt = true;
                }
            }

            if (corrupt)
            {
                Trace.TraceWarning("Corrupted persistent assembly cache entry: {0}", path);
                File.Delete(path);
                slot = null;
                fingerprint = null;
                return null;
            }
            return result;
        }

        private T WithLock<T>(string key, Func<T> action)
        {
            return WithLock(key, action, LockTimeoutMilliseconds, true);
        }

        [System.Security.SecuritySafeCritical]
        private T WithLock<T>(string key, Func<T> action, int timeoutMilliseconds, bool throwOnTimeout)
        {
            try
            {
                string lockName;
                using (SHA256 sha = SHA256.Create())
                {
                    string digest = key.Substring(key.Length - 64);
                    byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(cachePath.ToUpperInvariant() + "|" + digest));
                    lockName = "Global\\RazorEngine.PersistentAssemblyStore." + BitConverter.ToString(hash).Replace("-", "");
                }

                using (var mutex = new Mutex(false, lockName))
                {
                    bool acquired = false;
                    try
                    {
                        try
                        {
                            acquired = mutex.WaitOne(timeoutMilliseconds);
                        }
                        catch (AbandonedMutexException)
                        {
                            acquired = true;
                        }
                        if (!acquired)
                        {
                            if (throwOnTimeout)
                                throw new IOException("Timed out waiting for the persistent assembly cache lock.");
                            return default(T);
                        }
                        return action();
                    }
                    finally
                    {
                        if (acquired)
                            mutex.ReleaseMutex();
                    }
                }
            }
            catch (IOException ex)
            {
                Trace.TraceError("Persistent assembly cache I/O failure: {0}", ex);
                throw;
            }
            catch (UnauthorizedAccessException ex)
            {
                Trace.TraceError("Persistent assembly cache access failure: {0}", ex);
                throw;
            }
        }

        private static string ValidateIdentity(string slot)
        {
            if (slot == null)
                throw new ArgumentNullException("slot");
            int labelLength = slot.Length - 66;
            if (labelLength < 1 || labelLength > 40 ||
                slot[labelLength] != '-' || slot[labelLength + 1] != '-')
                throw new ArgumentException("The slot must be a 1-40 character ASCII label followed by -- and 64 lowercase hex characters.", "slot");
            for (int i = 0; i < labelLength; i++)
            {
                char c = slot[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') || c == '_' || c == '-'))
                    throw new ArgumentException("The slot label contains invalid characters.", "slot");
            }
            for (int i = labelLength + 2; i < slot.Length; i++)
            {
                char c = slot[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    throw new ArgumentException("The slot digest must be lowercase hexadecimal.", "slot");
            }
            return slot;
        }

        private static byte[] ValidateFingerprint(string fingerprint)
        {
            if (fingerprint == null)
                throw new ArgumentNullException("fingerprint");
            try
            {
                var encoding = new UTF8Encoding(false, true);
                int length = encoding.GetByteCount(fingerprint);
                if (length == 0 || length > MaxFingerprintLength)
                    throw new ArgumentException("The fingerprint must contain 1 to 4096 UTF-8 bytes.", "fingerprint");
                return encoding.GetBytes(fingerprint);
            }
            catch (EncoderFallbackException ex)
            {
                throw new ArgumentException("The fingerprint must be valid Unicode.", "fingerprint", ex);
            }
        }

        private static byte[] CreateFooterInfo(int payloadLength, int slotLength, int fingerprintLength)
        {
            using (var stream = new MemoryStream(FooterInfoLength))
            {
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write((long)payloadLength);
                    writer.Write(slotLength);
                    writer.Write(fingerprintLength);
                    writer.Write(Version);
                    writer.Write(Magic);
                    writer.Flush();
                    return stream.ToArray();
                }
            }
        }

        private static byte[] ComputeChecksum(byte[] payload, byte[] slot, byte[] fingerprint, byte[] info)
        {
            using (SHA256 sha = SHA256.Create())
            {
                sha.TransformBlock(payload, 0, payload.Length, payload, 0);
                sha.TransformBlock(slot, 0, slot.Length, slot, 0);
                sha.TransformBlock(fingerprint, 0, fingerprint.Length, fingerprint, 0);
                sha.TransformFinalBlock(info, 0, info.Length);
                return sha.Hash;
            }
        }

        private static bool IsDll(byte[] payload)
        {
            if (payload.Length < 64 || payload[0] != 'M' || payload[1] != 'Z')
                return false;
            int peOffset = BitConverter.ToInt32(payload, 0x3c);
            if (peOffset < 64 || peOffset > payload.Length - 24)
                return false;
            return payload[peOffset] == 'P' && payload[peOffset + 1] == 'E' &&
                payload[peOffset + 2] == 0 && payload[peOffset + 3] == 0 &&
                (payload[peOffset + 23] & 0x20) != 0;
        }

        private static bool EqualBytes(byte[] left, byte[] right)
        {
            if (left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                    return false;
            }
            return true;
        }
    }
}
