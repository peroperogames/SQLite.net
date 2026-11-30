/*
 * Copyright (c) PeroPeroGames Co., Ltd.
 *
 * High level API on top of the SQLite session extension.
 *
 * Typical client usage:
 *
 *   using (var session = db.BeginChangeSet(t => t != "LocalSettings"))
 *   using (var tx = ...) // or db.RunInTransaction(...)
 *   {
 *       // write through SQLTable / SQLObject / Insert / Update / Delete
 *       db.RunInTransaction(() => { ... });
 *       var changeSet = session.Generate();
 *       Upload(changeSet.Data);
 *   }
 *
 * Typical server usage:
 *
 *   changeSet.ApplyTo(serverDb, conflict =>
 *   {
 *       // inspect conflict.Table / Operation / Type / GetOld / GetNew
 *       return SQLiteChangeSetConflictAction.Abort;
 *   });
 *
 * The session captures changes made by the connection it was created on.
 * It must be used on the same thread/connection, and must be disposed before
 * the connection is closed. A session is not reset by Generate(); create a
 * new session per transaction.
 *
 * Enabled on platforms whose shipped SQLCipher build has the session
 * extension (Windows, Linux, Android, iOS, tvOS, macOS and WebGL).
 * visionOS is excluded until its native library is rebuilt.
 */

#if !USE_CSHARP_SQLITE && !USE_WP8_NATIVE_SQLITE && !USE_SQLITEPCL_RAW && !UNITY_VISIONOS

using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace SQLite
{
    public static class SQLiteChangeSetExtensions
    {
        /// <summary>
        /// Starts capturing row changes made on <paramref name="connection"/>.
        /// </summary>
        /// <param name="connection">Open connection to capture.</param>
        /// <param name="tableFilter">
        /// Optional predicate called when a table is first written.
        /// Return <c>true</c> to capture that table, <c>false</c> to ignore it.
        /// When <c>null</c>, all tables are attached.
        /// </param>
        /// <param name="database">Database name to capture, usually "main".</param>
        public static SQLiteChangeSetSession BeginChangeSet(
            this SQLiteConnection connection,
            Func<string, bool> tableFilter = null,
            string database = "main")
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));
            return new SQLiteChangeSetSession(connection, tableFilter, database);
        }

        /// <summary>
        /// Runs <paramref name="action"/> in a transaction, captures the net
        /// row changes and returns them as a changeset.
        /// </summary>
        public static SQLiteChangeSet CaptureChangeSet(
            this SQLiteConnection connection,
            Action action,
            Func<string, bool> tableFilter = null)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            using (var session = connection.BeginChangeSet(tableFilter))
            {
                connection.RunInTransaction(action);
                return session.Generate();
            }
        }
    }

    /// <summary>
    /// Captures changes made on a connection until <see cref="Generate"/> is called.
    /// </summary>
    /// <remarks>
    /// A session is not reset by <see cref="Generate"/>; it keeps accumulating
    /// changes until it is disposed. Create one session per transaction.
    /// </remarks>
    public sealed class SQLiteChangeSetSession : IDisposable
    {
        private SQLiteConnection _connection;
        private IntPtr _session;
        private Func<string, bool> _tableFilter;
        private SQLiteSessionTableFilterCallback _filterCallback;
        private GCHandle _filterHandle;
        private Exception _filterException;

        internal SQLiteChangeSetSession(SQLiteConnection connection, Func<string, bool> tableFilter, string database)
        {
            if (connection.Handle == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(connection));

            _connection = connection;

            var rc = SQLite3.SessionCreate(connection.Handle, database ?? "main", out _session);
            if (rc != SQLite3.Result.OK)
                throw SQLiteException.New(rc, SQLite3.GetErrmsg(connection.Handle));

            try
            {
                if (tableFilter != null)
                {
                    _tableFilter = tableFilter;
                    _filterCallback = OnTableFilter;
                    _filterHandle = GCHandle.Alloc(this, GCHandleType.Normal);
                    SQLite3.SessionTableFilter(_session, _filterCallback, GCHandle.ToIntPtr(_filterHandle));
                }
                else
                {
                    AttachAll();
                }
            }
            catch
            {
                if (_session != IntPtr.Zero)
                {
                    SQLite3.SessionDelete(_session);
                    _session = IntPtr.Zero;
                }

                if (_filterHandle.IsAllocated)
                    _filterHandle.Free();

                _connection = null;
                _tableFilter = null;
                _filterCallback = null;
                throw;
            }
        }

        /// <summary>Whether the session has recorded no changes so far.</summary>
        public bool IsEmpty
        {
            get
            {
                ThrowIfDisposed();
                return SQLite3.SessionIsEmpty(_session) != 0;
            }
        }

        /// <summary>Starts capturing changes for one table.</summary>
        public void Attach(string table)
        {
            ThrowIfDisposed();
            if (table == null)
                throw new ArgumentNullException(nameof(table));

            var rc = SQLite3.SessionAttach(_session, table);
            if (rc != SQLite3.Result.OK)
                throw SQLiteException.New(rc, SQLite3.GetErrmsg(_connection.Handle));
        }

        /// <summary>Starts capturing changes for every table.</summary>
        public void AttachAll()
        {
            ThrowIfDisposed();
            if (_tableFilter != null)
                throw new InvalidOperationException("Cannot AttachAll when a table filter was supplied.");

            var rc = SQLite3.SessionAttachAll(_session, IntPtr.Zero);
            if (rc != SQLite3.Result.OK)
                throw SQLiteException.New(rc, SQLite3.GetErrmsg(_connection.Handle));
        }

        /// <summary>
        /// Attaches the difference between <paramref name="table"/> in
        /// <paramref name="fromDatabase"/> and the same table in this session's
        /// database. The resulting changeset updates the from-table to match
        /// the session's database.
        /// </summary>
        public void Diff(string fromDatabase, string table)
        {
            ThrowIfDisposed();
            if (fromDatabase == null)
                throw new ArgumentNullException(nameof(fromDatabase));
            if (table == null)
                throw new ArgumentNullException(nameof(table));

            var rc = SQLite3.SessionDiff(_session, fromDatabase, table, out var errorPtr);
            if (rc == SQLite3.Result.OK)
                return;

            string message = null;
            if (errorPtr != IntPtr.Zero)
            {
                message = SQLiteChangeSetUtil.PtrToStringUtf8(errorPtr);
                SQLite3.Free(errorPtr);
            }

            throw SQLiteException.New(rc, message ?? SQLite3.GetErrmsg(_connection.Handle));
        }

        /// <summary>
        /// Builds the changeset blob for all changes recorded by this session.
        /// Safe to call before or after commit, but only send it after commit.
        /// </summary>
        public SQLiteChangeSet Generate()
        {
            ThrowIfDisposed();

            if (_filterException != null)
            {
                var exception = _filterException;
                _filterException = null;
                ExceptionDispatchInfo.Capture(exception).Throw();
                return null; // unreachable
            }

            var rc = SQLite3.SessionChangeset(_session, out var length, out var pointer);
            if (rc != SQLite3.Result.OK)
                throw SQLiteException.New(rc, SQLite3.GetErrmsg(_connection.Handle));

            try
            {
                if (length <= 0 || pointer == IntPtr.Zero)
                    return SQLiteChangeSet.Empty;

                var data = new byte[length];
                Marshal.Copy(pointer, data, 0, length);
                return new SQLiteChangeSet(data);
            }
            finally
            {
                if (pointer != IntPtr.Zero)
                    SQLite3.Free(pointer);
            }
        }

        public void Dispose()
        {
            if (_session != IntPtr.Zero)
            {
                SQLite3.SessionDelete(_session);
                _session = IntPtr.Zero;
            }

            if (_filterHandle.IsAllocated)
                _filterHandle.Free();

            _connection = null;
            _tableFilter = null;
            _filterCallback = null;
        }

        private void ThrowIfDisposed()
        {
            if (_session == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(SQLiteChangeSetSession));
            if (_connection == null || _connection.Handle == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(SQLiteConnection));
        }

#if UNITY_2018_1_OR_NEWER
        [AOT.MonoPInvokeCallback(typeof(SQLiteSessionTableFilterCallback))]
#endif
        private static int OnTableFilter(IntPtr pCtx, IntPtr zTab)
        {
            SQLiteChangeSetSession session;
            try
            {
                session = GCHandle.FromIntPtr(pCtx).Target as SQLiteChangeSetSession;
            }
            catch
            {
                return 0;
            }

            if (session == null || session._tableFilter == null)
                return 0;

            try
            {
                var table = SQLiteChangeSetUtil.PtrToStringUtf8(zTab);
                return session._tableFilter(table) ? 1 : 0;
            }
            catch (Exception exception)
            {
                // Never let a managed exception unwind through native code.
                session._filterException = exception;
                return 0;
            }
        }
    }

    /// <summary>
    /// An immutable SQLite changeset blob.
    /// </summary>
    public sealed class SQLiteChangeSet
    {
        public static readonly SQLiteChangeSet Empty = new SQLiteChangeSet(new byte[0]);

        public byte[] Data { get; }
        public int Length => Data.Length;
        public bool IsEmpty => Data.Length == 0;

        public SQLiteChangeSet(byte[] data)
        {
            Data = data ?? throw new ArgumentNullException(nameof(data));
        }

        /// <summary>
        /// Enumerates the rows contained in this changeset. The table names and
        /// primary key flags are exposed as well, which is useful for logging
        /// and for building a portable JSON representation.
        /// </summary>
        public IEnumerable<SQLiteChange> Changes
        {
            get { return new SQLiteChangeSetEnumerable(Data); }
        }

        /// <summary>Returns a changeset that undoes this one.</summary>
        public SQLiteChangeSet Invert()
        {
            var data = Data;
            if (data.Length == 0)
                return Empty;

            unsafe
            {
                fixed (byte* input = data)
                {
                    var rc = SQLite3.ChangesetInvert(data.Length, (IntPtr)input, out var length, out var output);
                    if (rc != SQLite3.Result.OK)
                        throw SQLiteException.New(rc, "Failed to invert changeset");

                    try
                    {
                        if (length <= 0 || output == IntPtr.Zero)
                            return Empty;

                        var result = new byte[length];
                        Marshal.Copy(output, result, 0, length);
                        return new SQLiteChangeSet(result);
                    }
                    finally
                    {
                        if (output != IntPtr.Zero)
                            SQLite3.Free(output);
                    }
                }
            }
        }

        /// <summary>
        /// Applies this changeset to <paramref name="connection"/>.
        /// Conflicts are handled by <paramref name="defaultAction"/>.
        /// </summary>
        public void ApplyTo(
            SQLiteConnection connection,
            SQLiteChangeSetConflictAction defaultAction = SQLiteChangeSetConflictAction.Abort)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));

            switch (defaultAction)
            {
                case SQLiteChangeSetConflictAction.Omit:
                    Apply(connection, OmitOnConflict);
                    break;
                case SQLiteChangeSetConflictAction.Replace:
                    Apply(connection, ReplaceOnConflict);
                    break;
                default:
                    Apply(connection, AbortOnConflict);
                    break;
            }
        }

        /// <summary>
        /// Applies this changeset to <paramref name="connection"/>, delegating
        /// every conflict to <paramref name="conflictHandler"/>.
        /// </summary>
        public void ApplyTo(
            SQLiteConnection connection,
            Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> conflictHandler)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));
            if (conflictHandler == null)
                throw new ArgumentNullException(nameof(conflictHandler));

            Apply(connection, conflictHandler);
        }

        private static readonly Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> AbortOnConflict =
            _ => SQLiteChangeSetConflictAction.Abort;

        private static readonly Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> OmitOnConflict =
            _ => SQLiteChangeSetConflictAction.Omit;

        private static readonly Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> ReplaceOnConflict =
            _ => SQLiteChangeSetConflictAction.Replace;

        private void Apply(
            SQLiteConnection connection,
            Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> conflictHandler)
        {
            if (connection.Handle == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(connection));

            var data = Data;
            if (data.Length == 0)
                return;

            var context = new ApplyContext(conflictHandler);
            var handle = GCHandle.Alloc(context, GCHandleType.Normal);

            try
            {
                unsafe
                {
                    fixed (byte* pointer = data)
                    {
                        var rc = SQLite3.ChangesetApply(
                            connection.Handle,
                            data.Length,
                            (IntPtr)pointer,
                            null,
                            OnConflict,
                            GCHandle.ToIntPtr(handle));

                        if (context.Exception != null)
                        {
                            ExceptionDispatchInfo.Capture(context.Exception).Throw();
                        }

                        if (rc == SQLite3.Result.OK)
                            return;

                        if (rc == SQLite3.Result.Abort && context.AbortedConflict != null)
                            throw new SQLiteChangeSetConflictException(context.AbortedConflict);

                        throw SQLiteException.New(rc, SQLite3.GetErrmsg(connection.Handle));
                    }
                }
            }
            finally
            {
                handle.Free();
            }
        }

#if UNITY_2018_1_OR_NEWER
        [AOT.MonoPInvokeCallback(typeof(SQLiteChangeSetConflictCallback))]
#endif
        private static int OnConflict(IntPtr pCtx, int eConflict, IntPtr pIter)
        {
            ApplyContext context;
            try
            {
                context = GCHandle.FromIntPtr(pCtx).Target as ApplyContext;
            }
            catch
            {
                return (int)SQLiteChangeSetConflictAction.Abort;
            }

            if (context == null)
                return (int)SQLiteChangeSetConflictAction.Abort;

            try
            {
                var conflict = new SQLiteChangeSetConflict((SQLiteChangeSetConflictType)eConflict, pIter);
                var action = context.Handler(conflict);

                if (action == SQLiteChangeSetConflictAction.Abort)
                    context.AbortedConflict = conflict.ToInfo();

                return (int)action;
            }
            catch (Exception exception)
            {
                context.Exception = exception;
                return (int)SQLiteChangeSetConflictAction.Abort;
            }
        }

        private sealed class ApplyContext
        {
            public readonly Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> Handler;
            public Exception Exception;
            public SQLiteChangeSetConflictInfo AbortedConflict;

            public ApplyContext(Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> handler)
            {
                Handler = handler;
            }
        }

        private sealed class SQLiteChangeSetEnumerable : IEnumerable<SQLiteChange>
        {
            private readonly byte[] _data;

            public SQLiteChangeSetEnumerable(byte[] data)
            {
                _data = data;
            }

            public IEnumerator<SQLiteChange> GetEnumerator()
            {
                return new SQLiteChangeSetEnumerator(_data);
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
        }

        private sealed class SQLiteChangeSetEnumerator : IEnumerator<SQLiteChange>
        {
            private readonly byte[] _data;
            private GCHandle _dataHandle;
            private IntPtr _iter;
            private SQLiteChange _current;
            private bool _started;
            private bool _finished;

            public SQLiteChangeSetEnumerator(byte[] data)
            {
                _data = data;
            }

            public SQLiteChange Current => _current;
            object IEnumerator.Current => _current;

            public bool MoveNext()
            {
                if (_finished)
                    return false;

                if (!_started)
                {
                    _started = true;
                    if (_data.Length == 0)
                    {
                        _finished = true;
                        return false;
                    }

                    _dataHandle = GCHandle.Alloc(_data, GCHandleType.Pinned);
                    var rc = SQLite3.ChangesetStart(
                        out _iter,
                        _data.Length,
                        _dataHandle.AddrOfPinnedObject());

                    if (rc != SQLite3.Result.OK)
                    {
                        _dataHandle.Free();
                        _finished = true;
                        throw SQLiteException.New(rc, "Failed to start changeset iterator");
                    }
                }

                var next = SQLite3.ChangesetNext(_iter);
                if (next == SQLite3.Result.Done)
                {
                    _current = default;
                    _finished = true;
                    return false;
                }

                if (next != SQLite3.Result.Row)
                {
                    _finished = true;
                    throw SQLiteException.New(next, "Failed to iterate changeset");
                }

                _current = ReadChange(_iter);
                return true;
            }

            public void Reset()
            {
                throw new NotSupportedException();
            }

            public void Dispose()
            {
                if (_iter != IntPtr.Zero)
                {
                    SQLite3.ChangesetFinalize(_iter);
                    _iter = IntPtr.Zero;
                }

                if (_dataHandle.IsAllocated)
                    _dataHandle.Free();

                _finished = true;
            }

            private static SQLiteChange ReadChange(IntPtr iter)
            {
                var rc = SQLite3.ChangesetOp(iter, out var tablePtr, out var columnCount, out var op, out var indirect);
                if (rc != SQLite3.Result.OK)
                    throw SQLiteException.New(rc, "Failed to read changeset row");

                var operation = (SQLiteChangeSetOperation)op;
                var oldValues = new object[columnCount];
                var newValues = new object[columnCount];

                for (var i = 0; i < columnCount; i++)
                {
                    if (operation == SQLiteChangeSetOperation.Delete || operation == SQLiteChangeSetOperation.Update)
                        oldValues[i] = SQLiteChangeSetUtil.ReadValue(iter, i, true);

                    if (operation == SQLiteChangeSetOperation.Insert || operation == SQLiteChangeSetOperation.Update)
                        newValues[i] = SQLiteChangeSetUtil.ReadValue(iter, i, false);
                }

                var primaryKeys = new bool[columnCount];
                rc = SQLite3.ChangesetPk(iter, out var pkPtr, out var pkCount);
                if (rc == SQLite3.Result.OK && pkPtr != IntPtr.Zero)
                {
                    var count = Math.Min(columnCount, pkCount);
                    var bytes = new byte[count];
                    Marshal.Copy(pkPtr, bytes, 0, count);
                    for (var i = 0; i < count; i++)
                        primaryKeys[i] = bytes[i] != 0;
                }

                return new SQLiteChange(
                    SQLiteChangeSetUtil.PtrToStringUtf8(tablePtr),
                    operation,
                    indirect != 0,
                    columnCount,
                    oldValues,
                    newValues,
                    primaryKeys);
            }
        }
    }

    /// <summary>
    /// One row of a changeset, materialized so it can outlive the iterator.
    /// </summary>
    public readonly struct SQLiteChange
    {
        private readonly object[] _oldValues;
        private readonly object[] _newValues;
        private readonly bool[] _primaryKeys;

        public string Table { get; }
        public SQLiteChangeSetOperation Operation { get; }
        public bool IsIndirect { get; }
        public int ColumnCount { get; }

        internal SQLiteChange(
            string table,
            SQLiteChangeSetOperation operation,
            bool isIndirect,
            int columnCount,
            object[] oldValues,
            object[] newValues,
            bool[] primaryKeys)
        {
            Table = table;
            Operation = operation;
            IsIndirect = isIndirect;
            ColumnCount = columnCount;
            _oldValues = oldValues;
            _newValues = newValues;
            _primaryKeys = primaryKeys;
        }

        public bool IsPrimaryKey(int column)
        {
            return _primaryKeys != null && column >= 0 && column < _primaryKeys.Length && _primaryKeys[column];
        }

        public object GetOld(int column)
        {
            return Get(_oldValues, column);
        }

        public object GetNew(int column)
        {
            return Get(_newValues, column);
        }

        private static object Get(object[] values, int column)
        {
            if (values == null || column < 0 || column >= values.Length)
                return null;
            return values[column];
        }
    }

    /// <summary>
    /// Conflict passed to a changeset conflict handler. Valid only for the
    /// duration of the handler call.
    /// </summary>
    public readonly struct SQLiteChangeSetConflict
    {
        private readonly IntPtr _iter;

        public SQLiteChangeSetConflictType Type { get; }
        public string Table { get; }
        public SQLiteChangeSetOperation Operation { get; }
        public bool IsIndirect { get; }
        public int ColumnCount { get; }

        internal SQLiteChangeSetConflict(SQLiteChangeSetConflictType type, IntPtr iter)
        {
            Type = type;
            _iter = iter;
            Table = null;
            Operation = default(SQLiteChangeSetOperation);
            IsIndirect = false;
            ColumnCount = 0;

            var rc = SQLite3.ChangesetOp(iter, out var tablePtr, out var columnCount, out var op, out var indirect);
            if (rc == SQLite3.Result.OK)
            {
                Table = SQLiteChangeSetUtil.PtrToStringUtf8(tablePtr);
                ColumnCount = columnCount;
                Operation = (SQLiteChangeSetOperation)op;
                IsIndirect = indirect != 0;
            }
        }

        public object GetOld(int column)
        {
            return _iter == IntPtr.Zero ? null : SQLiteChangeSetUtil.ReadValue(_iter, column, true);
        }

        public object GetNew(int column)
        {
            return _iter == IntPtr.Zero ? null : SQLiteChangeSetUtil.ReadValue(_iter, column, false);
        }

        internal SQLiteChangeSetConflictInfo ToInfo()
        {
            return new SQLiteChangeSetConflictInfo(Type, Table, Operation, ColumnCount);
        }
    }

    /// <summary>Copied conflict metadata, safe to store/log.</summary>
    public sealed class SQLiteChangeSetConflictInfo
    {
        public SQLiteChangeSetConflictType Type { get; }
        public string Table { get; }
        public SQLiteChangeSetOperation Operation { get; }
        public int ColumnCount { get; }

        internal SQLiteChangeSetConflictInfo(
            SQLiteChangeSetConflictType type,
            string table,
            SQLiteChangeSetOperation operation,
            int columnCount)
        {
            Type = type;
            Table = table;
            Operation = operation;
            ColumnCount = columnCount;
        }

        public override string ToString()
        {
            return $"{Type} on '{Table}' ({Operation})";
        }
    }

    /// <summary>Thrown when a conflict handler chose Abort.</summary>
    public sealed class SQLiteChangeSetConflictException : Exception
    {
        public SQLiteChangeSetConflictInfo Conflict { get; }

        public SQLiteChangeSetConflictException(SQLiteChangeSetConflictInfo conflict)
            : base($"Changeset conflict ({conflict.Type}) on table '{conflict.Table}' while applying {conflict.Operation}.")
        {
            Conflict = conflict;
        }
    }

    internal static class SQLiteChangeSetUtil
    {
        public static string PtrToStringUtf8(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero)
                return null;

            var length = 0;
            while (Marshal.ReadByte(pointer, length) != 0)
                length++;

            if (length == 0)
                return string.Empty;

            var bytes = new byte[length];
            Marshal.Copy(pointer, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        public static object ReadValue(IntPtr iter, int column, bool old)
        {
            if (iter == IntPtr.Zero)
                return null;

            SQLite3.Result rc;
            IntPtr value;
            if (old)
                rc = SQLite3.ChangesetOld(iter, column, out value);
            else
                rc = SQLite3.ChangesetNew(iter, column, out value);

            if (rc != SQLite3.Result.OK || value == IntPtr.Zero)
                return null;

            switch (SQLite3.ValueType(value))
            {
                case 1: // SQLITE_INTEGER
                    return SQLite3.ValueInt64(value);
                case 2: // SQLITE_FLOAT
                    return SQLite3.ValueDouble(value);
                case 3: // SQLITE_TEXT
                    var text = SQLite3.ValueText16(value);
                    if (text == IntPtr.Zero)
                        return null;
                    return Marshal.PtrToStringUni(text, SQLite3.ValueBytes16(value) / 2);
                case 4: // SQLITE_BLOB
                    var blobLength = SQLite3.ValueBytes(value);
                    if (blobLength == 0)
                        return new byte[0];
                    var blob = SQLite3.ValueBlob(value);
                    if (blob == IntPtr.Zero)
                        return null;
                    var data = new byte[blobLength];
                    Marshal.Copy(blob, data, 0, blobLength);
                    return data;
                default: // SQLITE_NULL
                    return null;
            }
        }
    }
}

#endif
