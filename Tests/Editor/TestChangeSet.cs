#if !USE_CSHARP_SQLITE && !USE_WP8_NATIVE_SQLITE && !USE_SQLITEPCL_RAW && !UNITY_VISIONOS
using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using SQLite;

namespace Gilzoide.SqliteNet.Tests.Editor
{
    [Table("cs_rows")]
    public class ChangeSetRow
    {
        [PrimaryKey] public int Id { get; set; }
        public string Name { get; set; }
        public double Value { get; set; }
    }

    [Table("cs_other")]
    public class ChangeSetOtherRow
    {
        [PrimaryKey] public int Id { get; set; }
        public string Name { get; set; }
    }

    [Table("cs_compound")]
    public class ChangeSetCompoundRow
    {
        public int A { get; set; }
        public string B { get; set; }
        public string V { get; set; }
    }

    [Table("cs_types")]
    public class ChangeSetTypeRow
    {
        [PrimaryKey] public int Id { get; set; }
        public string Text { get; set; }
        public byte[] Blob { get; set; }
        public double Number { get; set; }
        public bool Flag { get; set; }
    }

    public class TestChangeSet
    {
        private static SQLiteConnection Open()
        {
            return new SQLiteConnection("");
        }

        [Test]
        public void NetChangesApplyToTarget()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetRow>();

            var seed = new[]
            {
                new ChangeSetRow { Id = 1, Name = "a", Value = 1 },
                new ChangeSetRow { Id = 3, Name = "c", Value = 3 },
            };
            foreach (var row in seed)
            {
                a.Insert(row);
                b.Insert(row);
            }

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() =>
            {
                a.Update(new ChangeSetRow { Id = 1, Name = "b", Value = 2 });
                a.Insert(new ChangeSetRow { Id = 2, Name = "x", Value = 9 });
                a.Delete<ChangeSetRow>(3);
            });

            var changeset = session.Generate();
            Assert.IsFalse(changeset.IsEmpty);
            changeset.ApplyTo(b);

            var rows = b.Table<ChangeSetRow>().OrderBy(row => row.Id).ToList();
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual(1, rows[0].Id);
            Assert.AreEqual("b", rows[0].Name);
            Assert.AreEqual(2, rows[0].Value);
            Assert.AreEqual(2, rows[1].Id);
            Assert.AreEqual("x", rows[1].Name);
        }

        [Test]
        public void InsertThenDeleteProducesEmptyChangeset()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetRow>();

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() =>
            {
                a.Insert(new ChangeSetRow { Id = 5, Name = "temporary", Value = 5 });
                a.Delete<ChangeSetRow>(5);
            });

            var changeset = session.Generate();
            Assert.IsTrue(changeset.IsEmpty);
            changeset.ApplyTo(b);
            Assert.AreEqual(0, b.Table<ChangeSetRow>().Count());
        }

        private static SQLiteChangeSet CreateUpdateConflict(out SQLiteConnection a, out SQLiteConnection b)
        {
            var connectionA = Open();
            var connectionB = Open();
            a = connectionA;
            b = connectionB;

            connectionA.CreateTable<ChangeSetRow>();
            connectionB.CreateTable<ChangeSetRow>();
            connectionA.Insert(new ChangeSetRow { Id = 1, Name = "a", Value = 1 });
            connectionB.Insert(new ChangeSetRow { Id = 1, Name = "old", Value = 0 });

            using var session = connectionA.BeginChangeSet();
            connectionA.RunInTransaction(() => connectionA.Update(new ChangeSetRow { Id = 1, Name = "new", Value = 2 }));
            return session.Generate();
        }

        [Test]
        public void ConflictCanBeReplaced()
        {
            var changeset = CreateUpdateConflict(out var a, out var b);
            using var _a = a;
            using var _b = b;

            var conflicts = 0;
            changeset.ApplyTo(b, conflict =>
            {
                conflicts++;
                Assert.AreEqual("cs_rows", conflict.Table);
                Assert.AreEqual(SQLiteChangeSetOperation.Update, conflict.Operation);
                return SQLiteChangeSetConflictAction.Replace;
            });

            Assert.AreEqual(1, conflicts);
            Assert.AreEqual("new", b.Find<ChangeSetRow>(1).Name);
        }

        [Test]
        public void ConflictCanBeOmitted()
        {
            var changeset = CreateUpdateConflict(out var a, out var b);
            using var _a = a;
            using var _b = b;

            var conflicts = 0;
            changeset.ApplyTo(b, conflict =>
            {
                conflicts++;
                return SQLiteChangeSetConflictAction.Omit;
            });

            Assert.AreEqual(1, conflicts);
            Assert.AreEqual("old", b.Find<ChangeSetRow>(1).Name);
        }

        [Test]
        public void ConflictAbortThrowsAndLeavesTargetUnchanged()
        {
            var changeset = CreateUpdateConflict(out var a, out var b);
            using var _a = a;
            using var _b = b;

            var exception = Assert.Throws<SQLiteChangeSetConflictException>(
                () => changeset.ApplyTo(b, SQLiteChangeSetConflictAction.Abort));

            Assert.AreEqual("cs_rows", exception.Conflict.Table);
            Assert.AreEqual(SQLiteChangeSetOperation.Update, exception.Conflict.Operation);
            Assert.AreEqual("old", b.Find<ChangeSetRow>(1).Name);
        }

        [Test]
        public void ChangesEnumeratesRows()
        {
            using var a = Open();
            a.CreateTable<ChangeSetRow>();
            a.Insert(new ChangeSetRow { Id = 1, Name = "a", Value = 1 });
            a.Insert(new ChangeSetRow { Id = 2, Name = "b", Value = 2 });

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() =>
            {
                a.Update(new ChangeSetRow { Id = 1, Name = "new", Value = 10 });
                a.Insert(new ChangeSetRow { Id = 3, Name = "c", Value = 3 });
                a.Delete<ChangeSetRow>(2);
            });

            var changes = session.Generate().Changes.ToList();
            Assert.AreEqual(3, changes.Count);

            var update = changes.Single(change => change.Operation == SQLiteChangeSetOperation.Update);
            Assert.AreEqual("cs_rows", update.Table);
            Assert.IsTrue(update.IsPrimaryKey(0));
            Assert.AreEqual("a", update.GetOld(1));
            Assert.AreEqual("new", update.GetNew(1));
            Assert.IsTrue(changes.Any(change => change.Operation == SQLiteChangeSetOperation.Insert));
            Assert.IsTrue(changes.Any(change => change.Operation == SQLiteChangeSetOperation.Delete));
        }

        [Test]
        public void InvertRestoresTarget()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetRow>();
            a.Insert(new ChangeSetRow { Id = 1, Name = "old", Value = 1 });
            b.Insert(new ChangeSetRow { Id = 1, Name = "old", Value = 1 });

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() => a.Update(new ChangeSetRow { Id = 1, Name = "new", Value = 2 }));
            var changeset = session.Generate();

            changeset.ApplyTo(b);
            Assert.AreEqual("new", b.Find<ChangeSetRow>(1).Name);

            var inverted = changeset.Invert();
            Assert.IsFalse(inverted.IsEmpty);
            inverted.ApplyTo(b);
            Assert.AreEqual("old", b.Find<ChangeSetRow>(1).Name);
        }

        [Test]
        public void TableFilterCapturesOnlyMatchingTables()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            a.CreateTable<ChangeSetOtherRow>();
            b.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetOtherRow>();

            using var session = a.BeginChangeSet(table => table == "cs_rows");
            a.RunInTransaction(() =>
            {
                a.Insert(new ChangeSetRow { Id = 1, Name = "captured", Value = 1 });
                a.Insert(new ChangeSetOtherRow { Id = 1, Name = "ignored" });
            });

            var changeset = session.Generate();
            var changes = changeset.Changes.ToList();
            Assert.AreEqual(1, changes.Count);
            Assert.AreEqual("cs_rows", changes[0].Table);

            changeset.ApplyTo(b);
            Assert.AreEqual(1, b.Table<ChangeSetRow>().Count());
            Assert.AreEqual(0, b.Table<ChangeSetOtherRow>().Count());
        }

        [Test]
        public void CompoundPrimaryKeyIsSupported()
        {
            using var a = Open();
            using var b = Open();
            const string createTable = "CREATE TABLE cs_compound (A integer not null, B text not null, V text, PRIMARY KEY (A, B))";
            a.Execute(createTable);
            b.Execute(createTable);
            a.Execute("INSERT INTO cs_compound (A, B, V) VALUES (1, 'x', 'a')");
            a.Execute("INSERT INTO cs_compound (A, B, V) VALUES (1, 'y', 'b')");
            b.Execute("INSERT INTO cs_compound (A, B, V) VALUES (1, 'x', 'a')");
            b.Execute("INSERT INTO cs_compound (A, B, V) VALUES (1, 'y', 'b')");

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() =>
            {
                a.Execute("UPDATE cs_compound SET V = 'new' WHERE A = 1 AND B = 'x'");
                a.Execute("DELETE FROM cs_compound WHERE A = 1 AND B = 'y'");
                a.Execute("INSERT INTO cs_compound (A, B, V) VALUES (2, 'z', 'c')");
            });

            var changeset = session.Generate();
            changeset.ApplyTo(b);

            var rows = b.Query<ChangeSetCompoundRow>("SELECT * FROM cs_compound ORDER BY A, B");
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual(1, rows[0].A);
            Assert.AreEqual("x", rows[0].B);
            Assert.AreEqual("new", rows[0].V);
            Assert.AreEqual(2, rows[1].A);
            Assert.AreEqual("z", rows[1].B);
            Assert.AreEqual("c", rows[1].V);
        }

        [Test]
        public void ValuesRoundTripThroughChangeset()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetTypeRow>();
            b.CreateTable<ChangeSetTypeRow>();

            var blob = new byte[] { 1, 2, 3, 4 };
            using var session = a.BeginChangeSet();
            a.RunInTransaction(() =>
            {
                a.Insert(new ChangeSetTypeRow { Id = 1, Text = "hello", Blob = blob, Number = 1.5, Flag = true });
                a.Insert(new ChangeSetTypeRow { Id = 2, Text = null, Blob = null, Number = 0, Flag = false });
            });

            session.Generate().ApplyTo(b);

            var first = b.Find<ChangeSetTypeRow>(1);
            Assert.AreEqual("hello", first.Text);
            CollectionAssert.AreEqual(blob, first.Blob);
            Assert.AreEqual(1.5, first.Number);
            Assert.IsTrue(first.Flag);

            var second = b.Find<ChangeSetTypeRow>(2);
            Assert.IsNull(second.Text);
            Assert.IsNull(second.Blob);
            Assert.IsFalse(second.Flag);
        }

        [Test]
        public void CaptureChangeSetHelperWorks()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetRow>();

            var changeset = a.CaptureChangeSet(
                () => a.Insert(new ChangeSetRow { Id = 1, Name = "captured", Value = 1 }));

            Assert.IsFalse(changeset.IsEmpty);
            changeset.ApplyTo(b);
            Assert.AreEqual("captured", b.Find<ChangeSetRow>(1).Name);
        }

        [Test]
        public void DiffFromAttachedDatabase()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetRow>();
            a.Insert(new ChangeSetRow { Id = 1, Name = "new", Value = 2 });
            b.Insert(new ChangeSetRow { Id = 1, Name = "old", Value = 1 });

            a.Execute("ATTACH DATABASE ':memory:' AS old");
            a.Execute("CREATE TABLE old.cs_rows (Id integer primary key, Name text, Value real)");
            a.Execute("INSERT INTO old.cs_rows (Id, Name, Value) VALUES (1, 'old', 1)");

            using var session = a.BeginChangeSet();
            session.Diff("old", "cs_rows");
            var changeset = session.Generate();

            Assert.IsFalse(changeset.IsEmpty);
            changeset.ApplyTo(b);
            Assert.AreEqual("new", b.Find<ChangeSetRow>(1).Name);
        }

        [Test]
        public void ApplyRollsBackWhenConflictAborts()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetRow>();
            a.Insert(new ChangeSetRow { Id = 1, Name = "a", Value = 1 });
            a.Insert(new ChangeSetRow { Id = 2, Name = "b", Value = 2 });
            b.Insert(new ChangeSetRow { Id = 1, Name = "a", Value = 1 });

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() =>
            {
                a.Update(new ChangeSetRow { Id = 1, Name = "new1", Value = 10 });
                a.Update(new ChangeSetRow { Id = 2, Name = "new2", Value = 20 });
            });
            var changeset = session.Generate();

            Assert.Throws<SQLiteChangeSetConflictException>(
                () => changeset.ApplyTo(b, SQLiteChangeSetConflictAction.Abort));

            // Row 1 was applied before row 2 hit NotFound; the apply transaction
            // must have rolled the whole target back.
            Assert.AreEqual(1, b.Table<ChangeSetRow>().Count());
            Assert.AreEqual("a", b.Find<ChangeSetRow>(1).Name);
        }

        [Test]
        public void FilterExceptionRollsBackCapture()
        {
            using var a = Open();
            a.CreateTable<ChangeSetRow>();

            Assert.Throws<InvalidOperationException>(() =>
                a.CaptureChangeSet(
                    () => a.Insert(new ChangeSetRow { Id = 1, Name = "x", Value = 1 }),
                    table => throw new InvalidOperationException("filter failed")));

            Assert.AreEqual(0, a.Table<ChangeSetRow>().Count());
        }

        [Test]
        public void SessionCanBeDisposedAfterConnection()
        {
            var a = Open();
            a.CreateTable<ChangeSetRow>();
            var session = a.BeginChangeSet();
            a.Dispose();

            Assert.DoesNotThrow(() => session.Dispose());
        }

        [Test]
        public void MissingRowConflictIsNotFound()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetRow>();
            a.Insert(new ChangeSetRow { Id = 1, Name = "a", Value = 1 });

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() => a.Update(new ChangeSetRow { Id = 1, Name = "new", Value = 2 }));
            var changeset = session.Generate();

            var exception = Assert.Throws<SQLiteChangeSetConflictException>(
                () => changeset.ApplyTo(b, SQLiteChangeSetConflictAction.Abort));

            Assert.AreEqual(SQLiteChangeSetConflictType.NotFound, exception.Conflict.Type);
        }

        [Test]
        public void ApplyTableFilterSkipsOtherTables()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            a.CreateTable<ChangeSetOtherRow>();
            b.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetOtherRow>();

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() =>
            {
                a.Insert(new ChangeSetRow { Id = 1, Name = "captured", Value = 1 });
                a.Insert(new ChangeSetOtherRow { Id = 1, Name = "skipped" });
            });

            var changeset = session.Generate();
            changeset.ApplyTo(b, table => table == "cs_rows");

            Assert.AreEqual(1, b.Table<ChangeSetRow>().Count());
            Assert.AreEqual(0, b.Table<ChangeSetOtherRow>().Count());
        }

        [Test]
        public void DataIsDefensiveCopy()
        {
            using var a = Open();
            using var b = Open();
            a.CreateTable<ChangeSetRow>();
            b.CreateTable<ChangeSetRow>();

            var changeset = a.CaptureChangeSet(
                () => a.Insert(new ChangeSetRow { Id = 1, Name = "payload", Value = 1 }));

            var copy = changeset.Data;
            var length = changeset.Length;
            copy[0] ^= 0xFF;

            Assert.AreEqual(length, changeset.Length);
            changeset.ApplyTo(b);
            Assert.AreEqual(1, b.Table<ChangeSetRow>().Count());
        }

        [Test]
        public void UnmodifiedColumnsHaveNoNewValue()
        {
            using var a = Open();
            a.CreateTable<ChangeSetRow>();
            a.Insert(new ChangeSetRow { Id = 1, Name = "a", Value = 1 });

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() => a.Execute("UPDATE cs_rows SET Name = 'new' WHERE Id = 1"));
            var change = session.Generate().Changes.Single();

            Assert.IsTrue(change.TryGetNew(1, out var name));
            Assert.AreEqual("new", name);
            Assert.IsFalse(change.TryGetNew(2, out _));
            Assert.IsTrue(change.TryGetOld(0, out _));
        }

        [Test]
        public void ExplicitNullIsPresent()
        {
            using var a = Open();
            a.CreateTable<ChangeSetRow>();

            using var session = a.BeginChangeSet();
            a.RunInTransaction(() => a.Insert(new ChangeSetRow { Id = 1, Name = null, Value = 0 }));
            var change = session.Generate().Changes.Single();

            Assert.IsTrue(change.TryGetNew(1, out var value));
            Assert.IsNull(value);
        }

        [Test]
        public void EncryptedDatabaseSessionWorks()
        {
            var directory = Path.Combine(Path.GetTempPath(), "sqlite-net-changeset-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var a = new SQLiteConnection(new SQLiteConnectionString(
                    Path.Combine(directory, "a.db"),
                    SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create,
                    true,
                    key: "test"));
                var b = new SQLiteConnection(new SQLiteConnectionString(
                    Path.Combine(directory, "b.db"),
                    SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create,
                    true,
                    key: "test"));
                using (a)
                using (b)
                {
                    a.CreateTable<ChangeSetRow>();
                    b.CreateTable<ChangeSetRow>();

                    using var session = a.BeginChangeSet();
                    a.RunInTransaction(() => a.Insert(new ChangeSetRow { Id = 1, Name = "encrypted", Value = 7 }));
                    session.Generate().ApplyTo(b);

                    Assert.AreEqual("encrypted", b.Find<ChangeSetRow>(1).Name);
                }
            }
            finally
            {
                try { Directory.Delete(directory, true); } catch { }
            }
        }
    }
}
#endif
