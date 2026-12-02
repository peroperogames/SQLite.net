#if !USE_CSHARP_SQLITE && !USE_WP8_NATIVE_SQLITE && !USE_SQLITEPCL_RAW && !UNITY_VISIONOS
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SQLite;

// ReSharper disable once CheckNamespace
namespace Gilzoide.SqliteNet.Tests.Editor
{
    public class TestVirtualFileSystem
    {
        [Test]
        public void VirtualFileSystemRoundTripsDatabase()
        {
            var fileSystem = new MemoryVirtualFileSystem();
            var vfsName = "test-vfs-" + Guid.NewGuid().ToString("N");
            SQLiteVfs.Register(vfsName, fileSystem);
            try
            {
                using (var db = Open(vfsName, "game.sqlite"))
                {
                    db.CreateTable<VfsRow>();
                    db.Insert(new VfsRow { Id = 1, Name = "hello" });
                }

                Assert.IsTrue(fileSystem.Exists("game.sqlite"));

                using (var db = Open(vfsName, "game.sqlite"))
                {
                    var row = db.Find<VfsRow>(1);
                    Assert.IsNotNull(row);
                    Assert.AreEqual("hello", row.Name);
                }
            }
            finally
            {
                SQLiteVfs.Unregister(vfsName);
            }
        }

        [Test]
        public void VirtualFileSystemCanBeUnregistered()
        {
            var vfsName = "test-vfs-" + Guid.NewGuid().ToString("N");
            SQLiteVfs.Register(vfsName, new MemoryVirtualFileSystem());
            SQLiteVfs.Unregister(vfsName);

            Assert.Throws<InvalidOperationException>(() => SQLiteVfs.Unregister(vfsName));
        }

        [Test]
        public void VirtualFileSystemUsesJournal()
        {
            var fileSystem = new MemoryVirtualFileSystem();
            var vfsName = "test-vfs-" + Guid.NewGuid().ToString("N");
            SQLiteVfs.Register(vfsName, fileSystem);
            try
            {
                using (var db = Open(vfsName, "journal.sqlite"))
                {
                    db.CreateTable<VfsRow>();
                    db.Insert(new VfsRow { Id = 1, Name = "journal" });
                }

                Assert.IsTrue(fileSystem.OpenedPaths.Any(path => path.EndsWith("-journal")));
            }
            finally
            {
                SQLiteVfs.Unregister(vfsName);
            }
        }

        [Test]
        public void SecondConnectionIsRejected()
        {
            var fileSystem = new MemoryVirtualFileSystem();
            var vfsName = "test-vfs-" + Guid.NewGuid().ToString("N");
            SQLiteVfs.Register(vfsName, fileSystem);
            try
            {
                using (var first = Open(vfsName, "locked.sqlite"))
                {
                    first.CreateTable<VfsRow>();
                    Assert.Throws<SQLiteException>(() =>
                    {
                        using var second = Open(vfsName, "locked.sqlite");
                    });
                }

                using (var reopened = Open(vfsName, "locked.sqlite"))
                {
                    Assert.AreEqual(0, reopened.Table<VfsRow>().Count());
                }
            }
            finally
            {
                SQLiteVfs.Unregister(vfsName);
            }
        }

        [Test]
        public void OpenFailureRecordsBackendError()
        {
            var vfsName = "test-vfs-" + Guid.NewGuid().ToString("N");
            SQLiteVfs.Register(vfsName, new ThrowingFileSystem());
            try
            {
                var exception = Assert.Throws<SQLiteException>(
                    () => Open(vfsName, "missing.sqlite"));
                StringAssert.Contains("missing.sqlite", exception.Message);
                StringAssert.Contains("boom", SQLiteVfs.LastError);
            }
            finally
            {
                SQLiteVfs.Unregister(vfsName);
            }
        }

        [Test]
        public void DefaultFileSystemRoundTripsDatabase()
        {
            var vfsName = "test-fs-" + Guid.NewGuid().ToString("N");
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "sqlite-vfs-" + Guid.NewGuid().ToString("N") + ".sqlite");
            SQLiteVfs.Register(vfsName, new SQLiteFileSystem());
            try
            {
                using (var db = Open(vfsName, path))
                {
                    db.CreateTable<VfsRow>();
                    db.Insert(new VfsRow { Id = 1, Name = "default" });
                }

                using (var db = Open(vfsName, path))
                {
                    Assert.AreEqual("default", db.Find<VfsRow>(1).Name);
                }
            }
            finally
            {
                SQLiteVfs.Unregister(vfsName);
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
            }
        }

        private static SQLiteConnection Open(string vfsName, string path)
        {
            return new SQLiteConnection(new SQLiteConnectionString(
                path,
                SQLiteOpenFlags.Create | SQLiteOpenFlags.ReadWrite,
                storeDateTimeAsTicks: true,
                vfsName: vfsName));
        }

        public sealed class VfsRow
        {
            [PrimaryKey]
            public int Id { get; set; }

            public string Name { get; set; }
        }

        private sealed class ThrowingFileSystem : ISQLiteVirtualFileSystem
        {
            public bool Exists(string path)
            {
                return false;
            }

            public ISQLiteVirtualFile Open(string path, SQLiteVirtualFileOpenFlags flags)
            {
                throw new System.IO.IOException("boom");
            }

            public void Delete(string path)
            {
            }

            public string GetFullPath(string path)
            {
                return path;
            }
        }

        private sealed class MemoryVirtualFileSystem : ISQLiteVirtualFileSystem
        {
            private readonly Dictionary<string, byte[]> _files =
                new Dictionary<string, byte[]>(StringComparer.Ordinal);

            public readonly HashSet<string> OpenedPaths =
                new HashSet<string>(StringComparer.Ordinal);

            public bool Exists(string path)
            {
                return _files.ContainsKey(path);
            }

            public ISQLiteVirtualFile Open(string path, SQLiteVirtualFileOpenFlags flags)
            {
                OpenedPaths.Add(path);
                byte[] data;
                if (!_files.TryGetValue(path, out data))
                {
                    if ((flags & SQLiteVirtualFileOpenFlags.Create) == 0)
                        return null;
                    data = Array.Empty<byte>();
                    _files[path] = data;
                }
                return new MemoryVirtualFile(this, path, data);
            }

            public void Delete(string path)
            {
                _files.Remove(path);
            }

            public string GetFullPath(string path)
            {
                return path;
            }

            internal void Set(string path, byte[] data)
            {
                _files[path] = data;
            }

            private sealed class MemoryVirtualFile : ISQLiteVirtualFile
            {
                private readonly MemoryVirtualFileSystem _fileSystem;
                private readonly string _path;
                private byte[] _data;

                public MemoryVirtualFile(
                    MemoryVirtualFileSystem fileSystem,
                    string path,
                    byte[] data)
                {
                    _fileSystem = fileSystem;
                    _path = path;
                    _data = data;
                }

                public long Length
                {
                    get { return _data.Length; }
                }

                public int Read(byte[] buffer, int offset, int count, long fileOffset)
                {
                    if (fileOffset >= _data.Length)
                        return 0;
                    var available = (int)Math.Min(count, _data.Length - fileOffset);
                    Array.Copy(_data, (int)fileOffset, buffer, offset, available);
                    return available;
                }

                public int Write(byte[] buffer, int offset, int count, long fileOffset)
                {
                    var required = (int)(fileOffset + count);
                    if (_data.Length < required)
                        Array.Resize(ref _data, required);
                    Array.Copy(buffer, offset, _data, (int)fileOffset, count);
                    _fileSystem.Set(_path, _data);
                    return count;
                }

                public void Truncate(long length)
                {
                    Array.Resize(ref _data, (int)length);
                    _fileSystem.Set(_path, _data);
                }

                public void Sync()
                {
                }

                public void Dispose()
                {
                    _fileSystem.Set(_path, _data);
                }
            }
        }
    }
}
#endif


