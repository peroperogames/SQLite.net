using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;
using SQLite;
using UnityEngine;

namespace Gilzoide.SqliteNet.Tests.Editor
{
    /// <summary>
    /// Loads the native SQLCipher plugin before any editor test opens a
    /// connection. Unity normally imports Plugins/lib automatically, but
    /// headless review/test harnesses that copy the package outside
    /// Assets/Packages do not run the plugin importer, so DllImport("sqlcipher")
    /// fails for every test with DllNotFoundException.
    /// </summary>
    [SetUpFixture]
    public class SQLiteNativeLibrarySetup
    {
        [OneTimeSetUp]
        public void LoadNativeLibrary()
        {
            // Do not probe DllImport("sqlcipher") before loading: Mono caches
            // the failed lookup and keeps failing even after LoadLibrary.
            var path = FindNativeLibrary();
            if (path != null)
            {
                try
                {
                    Load(path);
                }
                catch (DllNotFoundException)
                {
                }
                catch (BadImageFormatException)
                {
                }
            }

            if (!CanLoad())
            {
                if (path == null)
                    throw new DllNotFoundException(
                        "Could not find the native SQLCipher library. " +
                        "Expected one of: " + string.Join(", ", NativeRelativePaths));

                throw new DllNotFoundException(
                    "Loaded native SQLCipher from '" + path + "', but DllImport(\"sqlcipher\") still fails.");
            }
        }

        private static bool CanLoad()
        {
            try
            {
                SQLite3.LibVersionNumber();
                return true;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        private static string FindNativeLibrary()
        {
            var roots = new List<string>();
            AddRootAndParents(roots, Directory.GetCurrentDirectory());
            AddRootAndParents(roots, AppDomain.CurrentDomain.BaseDirectory);
            AddRootAndParents(roots, Application.dataPath);

            var assemblyDirectory = Path.GetDirectoryName(typeof(SQLiteConnection).Assembly.Location);
            AddRootAndParents(roots, assemblyDirectory);

            var candidates = new List<string>();
            foreach (var root in roots)
            {
                AddPackageRoots(candidates, root);
                candidates.Add(Path.Combine(root, "pkg"));
                candidates.Add(Path.Combine(root, ".ai-review", "pkg"));
                candidates.Add(Path.Combine(root, "Packages", "com.prpr.gilzoide.sqlite-net"));
                candidates.Add(Path.Combine(root, "Assets", "com.prpr.gilzoide.sqlite-net"));
            }

            foreach (var root in candidates)
            {
                foreach (var relativePath in NativeRelativePaths)
                {
                    var path = Path.Combine(root, relativePath);
                    if (File.Exists(path))
                        return Path.GetFullPath(path);
                }
            }

            // Last resort for harnesses that place the package in an unusual
            // directory: look inside the usual package roots only.
            foreach (var root in roots)
            {
                foreach (var directoryName in new[] { "Plugins", "pkg", ".ai-review", "Packages", "Assets" })
                {
                    var directory = Path.Combine(root, directoryName);
                    if (!Directory.Exists(directory))
                        continue;

                    try
                    {
                        foreach (var path in Directory.GetFiles(directory, NativeFileName, SearchOption.AllDirectories))
                            return Path.GetFullPath(path);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }

            return null;
        }

        private static void AddRootAndParents(List<string> roots, string path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            var current = Path.GetFullPath(path);
            for (var i = 0; i < 4 && !string.IsNullOrEmpty(current); i++)
            {
                if (!roots.Contains(current))
                    roots.Add(current);
                current = Path.GetDirectoryName(current);
            }
        }

        private static void AddPackageRoots(List<string> candidates, string root)
        {
            candidates.Add(root);
            candidates.Add(Path.Combine(root, "pkg"));
            candidates.Add(Path.Combine(root, ".ai-review", "pkg"));
        }

        private static void Load(string path)
        {
#if UNITY_EDITOR_WIN
            var handle = LoadLibraryEx(path, IntPtr.Zero, LoadWithAlteredSearchPath);
            if (handle == IntPtr.Zero)
                throw new DllNotFoundException(
                    "Failed to load '" + path + "' (Win32 error " + Marshal.GetLastWin32Error() + ").");
#else
            var handle = dlopen(path, RtldNow | RtldGlobal);
            if (handle == IntPtr.Zero)
                throw new DllNotFoundException("Failed to load '" + path + "'.");
#endif
        }

#if UNITY_EDITOR_WIN
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

        private const uint LoadWithAlteredSearchPath = 0x00000008;
#else
#if UNITY_EDITOR_OSX
        private const string DlLibrary = "libSystem.dylib";
        private const int RtldGlobal = 0x8;
#else
        private const string DlLibrary = "libdl.so.2";
        private const int RtldGlobal = 0x100;
#endif

        [DllImport(DlLibrary, SetLastError = true)]
        private static extern IntPtr dlopen(string fileName, int flags);

        private const int RtldNow = 2;
#endif

        private const string NativeFileName =
#if UNITY_EDITOR_WIN
            "sqlcipher.dll";
#elif UNITY_EDITOR_OSX
            "sqlcipher.dylib";
#else
            "libsqlcipher.so";
#endif

        private static readonly string[] NativeRelativePaths =
        {
#if UNITY_EDITOR_WIN
            Path.Combine("Plugins", "lib", "x64", "sqlcipher.dll"),
            Path.Combine("Plugins", "lib", "x86", "sqlcipher.dll"),
#elif UNITY_EDITOR_OSX
            Path.Combine("Plugins", "lib", "macOS", "sqlcipher.dylib"),
            Path.Combine("Plugins", "lib", "macOS", "arm64", "sqlcipher.dylib"),
            Path.Combine("Plugins", "lib", "macOS", "x86_64", "sqlcipher.dylib"),
#else
            Path.Combine("Plugins", "lib", "Linux", "libsqlcipher.so"),
#endif
        };
    }
}
