using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace RazorEngine.Compilation
{
    /// <summary>Temporary directories for applications hosted under a DNN application path.</summary>
    internal static class DnnTemporaryDirectories
    {
        private const string Prefix = "process-";
        private const string LockName = ".razorengine-owner";
        private const string Marker = "RazorEngine DNN temporary directory: ";
        private static readonly TimeSpan StaleAge = TimeSpan.FromHours(24);
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, FileStream> Owned =
            new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);

        static DnnTemporaryDirectories()
        {
            AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
        }

        private static void OnDomainUnload(object sender, EventArgs args)
        {
            List<string> paths;
            lock (Sync)
                paths = new List<string>(Owned.Keys);
            foreach (var path in paths)
                Release(path);
        }

        internal static bool IsManagedPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;
            lock (Sync)
            {
                if (Owned.ContainsKey(path))
                    return true;
            }
            if (!IsAvailable)
                return false;
            var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(fullPath);
            return (string.Equals(parent, Path.Combine(RootPath, "Temp"), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(parent, Path.Combine(RootPath, "Debug"), StringComparison.OrdinalIgnoreCase)) &&
                IsCandidateName(Path.GetFileName(fullPath));
        }

        internal static bool IsAvailable
        {
            get
            {
                try
                {
                    var path = AppDomain.CurrentDomain.GetData(".appPath") as string;
                    return !String.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path) && Directory.Exists(path);
                }
                catch (ArgumentException ex)
                {
                    Trace.TraceWarning("Could not check the DNN application path: {0}", ex);
                    return false;
                }
            }
        }

        internal static string RootPath
        {
            get
            {
                if (!IsAvailable)
                    throw new InvalidOperationException("A rooted, existing DNN application path is required.");
                return Path.GetFullPath(Path.Combine((string)AppDomain.CurrentDomain.GetData(".appPath"), "App_Data", "RazorEngine"));
            }
        }

        [System.Security.SecuritySafeCritical]
        internal static string Create(bool debug = false)
        {
            lock (Sync)
            {
                try
                {
                    var root = RootPath;
                    var temp = Path.Combine(root, debug ? "Debug" : "Temp");
                    Directory.CreateDirectory(temp);
                    CheckParents(root, temp);
                    var name = Prefix + Process.GetCurrentProcess().Id + "-" + Guid.NewGuid().ToString("N");
                    var path = Path.Combine(temp, name);
                    if (Path.DirectorySeparatorChar != '\\')
                        throw new PlatformNotSupportedException("DNN temporary directories require Windows.");
                    if (!CreateDirectory(path, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    CheckNotReparsePoint(path);
                    var owner = new FileStream(Path.Combine(path, LockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    var transferred = false;
                    try
                    {
                        var marker = System.Text.Encoding.UTF8.GetBytes(Marker + name);
                        owner.Write(marker, 0, marker.Length);
                        owner.Flush();
                        Owned.Add(path, owner);
                        transferred = true;
                        return path;
                    }
                    finally
                    {
                        if (!transferred)
                            owner.Dispose();
                    }
                }
                catch (IOException ex)
                {
                    Trace.TraceWarning("Could not create a DNN temporary directory: {0}", ex);
                    throw;
                }
                catch (UnauthorizedAccessException ex)
                {
                    Trace.TraceWarning("Could not create a DNN temporary directory: {0}", ex);
                    throw;
                }
                catch (Win32Exception ex)
                {
                    Trace.TraceWarning("Could not create a DNN temporary directory: {0}", ex);
                    throw;
                }
            }
        }

        internal static void Release(string path)
        {
            lock (Sync)
            {
                FileStream owner;
                if (path == null || !Owned.TryGetValue(path, out owner))
                    return;

                Owned.Remove(path);
                var readyToRemoveLock = false;
                try
                {
                    var temp = Path.GetDirectoryName(path);
                    CheckParents(Path.GetDirectoryName(temp), temp);
                    CheckNotReparsePoint(path);
                    DeleteContents(path, true);
                    readyToRemoveLock = true;
                }
                catch (IOException ex)
                {
                    Trace.TraceWarning("Could not clean DNN temporary directory '{0}': {1}", path, ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    Trace.TraceWarning("Could not clean DNN temporary directory '{0}': {1}", path, ex);
                }
                finally
                {
                    try
                    {
                        owner.Dispose();
                    }
                    catch (IOException ex)
                    {
                        readyToRemoveLock = false;
                        Trace.TraceWarning("Could not release DNN temporary directory '{0}': {1}", path, ex);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        readyToRemoveLock = false;
                        Trace.TraceWarning("Could not release DNN temporary directory '{0}': {1}", path, ex);
                    }
                }

                if (readyToRemoveLock)
                    RemoveLockAndDirectory(path);
            }
        }

        internal static void CleanupStale()
        {
            lock (Sync)
            {
                try
                {
                    // Sharing semantics on remote or non-Windows file systems cannot be assumed.
                    if (Path.DirectorySeparatorChar != '\\' || !IsAvailable)
                        return;
                    var root = RootPath;
                    foreach (var folder in new[] { "Temp", "Debug" })
                    {
                        var temp = Path.Combine(root, folder);
                        if (!Directory.Exists(temp))
                            continue;
                        CheckParents(root, temp);
                        if (new DriveInfo(Path.GetPathRoot(temp)).DriveType != DriveType.Fixed)
                        {
                            Trace.TraceWarning("Skipping DNN temporary cleanup on a non-local fixed drive: '{0}'", temp);
                            continue;
                        }
                        foreach (var path in Directory.EnumerateDirectories(temp, Prefix + "*", SearchOption.TopDirectoryOnly))
                            CleanupCandidate(path);
                    }
                }
                catch (IOException ex)
                {
                    Trace.TraceWarning("Could not scan DNN temporary directories: {0}", ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    Trace.TraceWarning("Could not scan DNN temporary directories: {0}", ex);
                }
            }
        }

        private static void CleanupCandidate(string path)
        {
            try
            {
                var name = Path.GetFileName(path);
                if (!IsCandidateName(name) || Owned.ContainsKey(path))
                    return;
                CheckNotReparsePoint(path);
                var lockPath = Path.Combine(path, LockName);
                CheckNotReparsePoint(lockPath);

                // An owner keeps this handle open exclusively for its entire lifetime.
                using (var owner = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (File.GetCreationTimeUtc(lockPath) > DateTime.UtcNow - StaleAge || owner.Length > 256)
                        return;
                    using (var reader = new StreamReader(owner, System.Text.Encoding.UTF8, true, 256, true))
                    {
                        if (reader.ReadToEnd() != Marker + name)
                            return;
                    }
                    DeleteContents(path, true);
                }
                RemoveLockAndDirectory(path);
            }
            catch (IOException ex)
            {
                Trace.TraceWarning("Skipping DNN temporary directory '{0}': {1}", path, ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                Trace.TraceWarning("Skipping DNN temporary directory '{0}': {1}", path, ex);
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

        private static bool IsCandidateName(string name)
        {
            if (!name.StartsWith(Prefix, StringComparison.Ordinal))
                return false;
            var separator = name.IndexOf('-', Prefix.Length);
            int pid;
            Guid id;
            return separator > Prefix.Length &&
                   Int32.TryParse(name.Substring(Prefix.Length, separator - Prefix.Length), out pid) && pid > 0 &&
                   Guid.TryParseExact(name.Substring(separator + 1), "N", out id);
        }

        private static void CheckParents(string root, string temp)
        {
            CheckNotReparsePoint(Path.GetDirectoryName(root));
            CheckNotReparsePoint(root);
            CheckNotReparsePoint(temp);
        }

        private static void CheckNotReparsePoint(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing to follow a reparse point: " + path);
        }

        private static void DeleteContents(string path, bool keepLock)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                if (keepLock && String.Equals(Path.GetFileName(entry), LockName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Refusing to delete a reparse point: " + entry);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    DeleteContents(entry, false);
                    Directory.Delete(entry, false);
                }
                else
                    File.Delete(entry);
            }
        }

        private static void RemoveLockAndDirectory(string path)
        {
            try
            {
                File.Delete(Path.Combine(path, LockName));
                Directory.Delete(path, false);
            }
            catch (IOException ex)
            {
                Trace.TraceWarning("Could not remove DNN temporary directory '{0}': {1}", path, ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                Trace.TraceWarning("Could not remove DNN temporary directory '{0}': {1}", path, ex);
            }
        }
    }
}
