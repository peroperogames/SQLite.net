/*
 * Copyright (c) PeroPeroGames Co., Ltd.
 *
 * High level API on top of the SQLite session extension.
 *
 * Typical client usage:
 *
 *   var changeSet = db.CaptureChangeSet(() =>
 *   {
 *       // write through SQLTable / SQLObject / Insert / Update / Delete
 *   }, table => table != "LocalSettings");
 *   Upload(changeSet.Data);
 *
 *   // Manual session: always check the filter before the transaction commits.
 *   using (var session = db.BeginChangeSet(table => table != "LocalSettings"))
 *   {
 *       db.RunInTransaction(() =>
 *       {
 *           // write ...
 *           session.ThrowIfFilterFailed();
 *       });
 *       Upload(session.Generate().Data);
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
 * the connection is closed. Call Dispose() to release the native session and
 * the filter callback state; the finalizer intentionally does not delete
 * native state, because deleting a session from the finalizer thread can race
 * with the connection. A session is not reset by Generate(); create a new
 * session per transaction.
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
                connection.RunInTransaction(() =>
                {
                    action();
                    // Filter failures happen on the native write path. Check
                    // before the transaction commits so a bad filter rolls the
                    // whole transaction back instead of silently dropping rows.
                    session.ThrowIfFilterFailed();
                });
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
        private bool _disposed;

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
                    _filterHandle = GCHandle.Alloc(this, GCHandleType.Weak);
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

        ~SQLiteChangeSetSession()
        {
            Dispose(false);
        }

        /// <summary>Whether the session has recorded no changes so far.</summary>
        public bool IsEmpty
        {
            get
            {
                ThrowIfDisposed();
                ThrowIfFilterFailed();
                return SQLite3.SessionIsEmpty(_session) != 0;
            }
        }

        /// <summary>Starts capturing changes for one table.</summary>
        public void Attach(string table)
        {
            ThrowIfDisposed();
            ThrowIfFilterFailed();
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
            ThrowIfFilterFailed();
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
            ThrowIfFilterFailed();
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
            ThrowIfFilterFailed();

            var rc = SQLite3.SessionChangeset(_session, out var length, out var pointer);
            if (rc != SQLite3.Result.OK)
                throw SQLiteException.New(rc, SQLite3.GetErrmsg(_connection.Handle));

            try
            {
                if (length <= 0 || pointer == IntPtr.Zero)
                    return SQLiteChangeSet.Empty;

                var data = new byte[length];
                Marshal.Copy(pointer, data, 0, length);
                return new SQLiteChangeSet(data, true);
            }
            finally
            {
                if (pointer != IntPtr.Zero)
                    SQLite3.Free(pointer);
            }
        }

        /// <summary>
        /// Throws the first exception raised by the table filter, if any.
        /// Call this before committing the transaction, or use
        /// <see cref="SQLiteChangeSetExtensions.CaptureChangeSet"/>, which
        /// checks it before commit and rolls the transaction back.
        /// </summary>
        public void ThrowIfFilterFailed()
        {
            var exception = _filterException;
            if (exception != null)
            {
                _filterException = null;
                ExceptionDispatchInfo.Capture(exception).Throw();
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (_disposed)
                return;

            _disposed = true;

            if (disposing && _session != IntPtr.Zero)
            {
                // If the connection is already closed, deleting the session
                // would hand a dangling sqlite3* to native code. Leak the
                // native session instead of crashing with use-after-free.
                if (_connection != null && _connection.Handle != IntPtr.Zero)
                    SQLite3.SessionDelete(_session);
                _session = IntPtr.Zero;
            }
            else
            {
                // Never delete a native session from the finalizer thread: it
                // may race with a connection still in use on another thread.
                // The native session is intentionally leaked in this case.
                _session = IntPtr.Zero;
            }

            if (disposing && _filterHandle.IsAllocated)
                _filterHandle.Free();
            // On the finalizer path the native session is leaked, so its
            // xFilter callback context must stay allocated too. Freeing the
            // GCHandle here would leave the native session with a dangling
            // pCtx the next time the connection writes a table.

            _connection = null;
            _tableFilter = null;
            _filterCallback = null;
            _filterException = null;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed || _session == IntPtr.Zero)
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
                // Keep the first failure so it is not masked by later ones.
                if (session._filterException == null)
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
        public static readonly SQLiteChangeSet Empty = new SQLiteChangeSet(new byte[0], true);

        private readonly byte[] _data;

        /// <summary>
        /// The raw changeset payload. This is a defensive copy; mutating it
        /// does not affect this instance.
        /// </summary>
        public byte[] Data => (byte[])_data.Clone();
        public int Length => _data.Length;
        public bool IsEmpty => _data.Length == 0;

        public SQLiteChangeSet(byte[] data)
            : this(data, false)
        {
        }

        internal SQLiteChangeSet(byte[] data, bool takeOwnership)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));
            _data = takeOwnership ? data : (byte[])data.Clone();
        }

        /// <summary>
        /// Enumerates the rows contained in this changeset. The table names and
        /// primary key flags are exposed as well, which is useful for logging
        /// and for building a portable JSON representation.
        /// </summary>
        public IEnumerable<SQLiteChange> Changes
        {
            get { return new SQLiteChangeSetEnumerable(_data); }
        }

        /// <summary>Returns a changeset that undoes this one.</summary>
        public SQLiteChangeSet Invert()
        {
            var data = _data;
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
                        return new SQLiteChangeSet(result, true);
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
                    Apply(connection, OmitOnConflict, null);
                    break;
                case SQLiteChangeSetConflictAction.Replace:
                    Apply(connection, ReplaceOnConflict, null);
                    break;
                default:
                    Apply(connection, AbortOnConflict, null);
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

            Apply(connection, conflictHandler, null);
        }

        /// <summary>
        /// Applies this changeset to <paramref name="connection"/>, but only
        /// for tables accepted by <paramref name="tableFilter"/>.
        /// </summary>
        /// <remarks>
        /// Use this overload when the changeset comes from an untrusted source,
        /// such as a client upload. Without a whitelist, every table present in
        /// the changeset is applied. Conflicts are handled by
        /// <paramref name="defaultAction"/>.
        /// </remarks>
        public void ApplyTo(
            SQLiteConnection connection,
            Func<string, bool> tableFilter,
            SQLiteChangeSetConflictAction defaultAction = SQLiteChangeSetConflictAction.Abort)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));
            if (tableFilter == null)
                throw new ArgumentNullException(nameof(tableFilter));

            switch (defaultAction)
            {
                case SQLiteChangeSetConflictAction.Omit:
                    Apply(connection, OmitOnConflict, tableFilter);
                    break;
                case SQLiteChangeSetConflictAction.Replace:
                    Apply(connection, ReplaceOnConflict, tableFilter);
                    break;
                default:
                    Apply(connection, AbortOnConflict, tableFilter);
                    break;
            }
        }

        /// <summary>
        /// Applies this changeset to <paramref name="connection"/>, only for
        /// tables accepted by <paramref name="tableFilter"/>, delegating every
        /// conflict to <paramref name="conflictHandler"/>.
        /// </summary>
        /// <remarks>
        /// Use this overload when the changeset comes from an untrusted source.
        /// </remarks>
        public void ApplyTo(
            SQLiteConnection connection,
            Func<string, bool> tableFilter,
            Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> conflictHandler)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));
            if (tableFilter == null)
                throw new ArgumentNullException(nameof(tableFilter));
            if (conflictHandler == null)
                throw new ArgumentNullException(nameof(conflictHandler));

            Apply(connection, conflictHandler, tableFilter);
        }

        private static readonly Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> AbortOnConflict =
            _ => SQLiteChangeSetConflictAction.Abort;

        private static readonly Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> OmitOnConflict =
            _ => SQLiteChangeSetConflictAction.Omit;

        private static readonly Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> ReplaceOnConflict =
            _ => SQLiteChangeSetConflictAction.Replace;

        private void Apply(
            SQLiteConnection connection,
            Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> conflictHandler,
            Func<string, bool> tableFilter)
        {
            if (connection.Handle == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(connection));

            var data = _data;
            if (data.Length == 0)
                return;

            connection.RunInTransaction(() =>
            {
                var context = new ApplyContext(conflictHandler, tableFilter);
                var handle = GCHandle.Alloc(context, GCHandleType.Normal);
                var filterCallback = tableFilter == null
                    ? null
                    : (SQLiteChangeSetTableFilterCallback)OnApplyTableFilter;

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
                                filterCallback,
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
            });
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
                if (context.Exception == null)
                    context.Exception = exception;
                return (int)SQLiteChangeSetConflictAction.Abort;
            }
        }

#if UNITY_2018_1_OR_NEWER
        [AOT.MonoPInvokeCallback(typeof(SQLiteChangeSetTableFilterCallback))]
#endif
        private static int OnApplyTableFilter(IntPtr pCtx, IntPtr zTab)
        {
            ApplyContext context;
            try
            {
                context = GCHandle.FromIntPtr(pCtx).Target as ApplyContext;
            }
            catch
            {
                return 0;
            }

            if (context == null || context.TableFilter == null)
                return 0;

            try
            {
                var table = SQLiteChangeSetUtil.PtrToStringUtf8(zTab);
                return context.TableFilter(table) ? 1 : 0;
            }
            catch (Exception exception)
            {
                if (context.Exception == null)
                    context.Exception = exception;
                return 0;
            }
        }

        private sealed class ApplyContext
        {
            public readonly Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> Handler;
            public readonly Func<string, bool> TableFilter;
            public Exception Exception;
            public SQLiteChangeSetConflictInfo AbortedConflict;

            public ApplyContext(
                Func<SQLiteChangeSetConflict, SQLiteChangeSetConflictAction> handler,
                Func<string, bool> tableFilter)
            {
                Handler = handler;
                TableFilter = tableFilter;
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
                var oldPresent = new bool[columnCount];
                var newPresent = new bool[columnCount];

                for (var i = 0; i < columnCount; i++)
                {
                    if (operation == SQLiteChangeSetOperation.Delete || operation == SQLiteChangeSetOperation.Update)
                        oldPresent[i] = SQLiteChangeSetUtil.TryReadValue(iter, i, true, out oldValues[i]);

                    if (operation == SQLiteChangeSetOperation.Insert || operation == SQLiteChangeSetOperation.Update)
                        newPresent[i] = SQLiteChangeSetUtil.TryReadValue(iter, i, false, out newValues[i]);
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
                    oldPresent,
                    newPresent,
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
        private readonly bool[] _oldPresent;
        private readonly bool[] _newPresent;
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
            bool[] oldPresent,
            bool[] newPresent,
            bool[] primaryKeys)
        {
            Table = table;
            Operation = operation;
            IsIndirect = isIndirect;
            ColumnCount = columnCount;
            _oldValues = oldValues;
            _newValues = newValues;
            _oldPresent = oldPresent;
            _newPresent = newPresent;
            _primaryKeys = primaryKeys;
        }

        public bool IsPrimaryKey(int column)
        {
            return _primaryKeys != null && column >= 0 && column < _primaryKeys.Length && _primaryKeys[column];
        }

        /// <summary>
        /// Whether this row has an old value for <paramref name="column"/>.
        /// UPDATE changesets only carry modified columns.
        /// </summary>
        public bool TryGetOld(int column, out object value)
        {
            if (_oldPresent != null && column >= 0 && column < _oldPresent.Length && _oldPresent[column])
            {
                value = _oldValues[column];
                return true;
            }

            value = null;
            return false;
        }

        /// <summary>
        /// Whether this row has a new value for <paramref name="column"/>.
        /// UPDATE changesets only carry modified columns; a missing value is
        /// different from an explicit NULL.
        /// </summary>
        public bool TryGetNew(int column, out object value)
        {
            if (_newPresent != null && column >= 0 && column < _newPresent.Length && _newPresent[column])
            {
                value = _newValues[column];
                return true;
            }

            value = null;
            return false;
        }

        /// <summary>Old value, or <c>null</c> when no old value was recorded.</summary>
        public object GetOld(int column)
        {
            TryGetOld(column, out var value);
            return value;
        }

        /// <summary>New value, or <c>null</c> when no new value was recorded.</summary>
        public object GetNew(int column)
        {
            TryGetNew(column, out var value);
            return value;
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

        /// <summary>
        /// Whether the conflict row has an old value for
        /// <paramref name="column"/>. UPDATE changesets only carry the modified
        /// columns, so an absent old value is not the same as NULL.
        /// </summary>
        public bool TryGetOld(int column, out object value)
        {
            if (_iter == IntPtr.Zero)
            {
                value = null;
                return false;
            }

            return SQLiteChangeSetUtil.TryReadValue(_iter, column, true, out value);
        }

        /// <summary>
        /// Whether the conflict row has a new value for
        /// <paramref name="column"/>. UPDATE changesets only carry the modified
        /// columns, so an absent new value is not the same as NULL.
        /// </summary>
        public bool TryGetNew(int column, out object value)
        {
            if (_iter == IntPtr.Zero)
            {
                value = null;
                return false;
            }

            return SQLiteChangeSetUtil.TryReadValue(_iter, column, false, out value);
        }

        public object GetOld(int column)
        {
            TryGetOld(column, out var value);
            return value;
        }

        public object GetNew(int column)
        {
            TryGetNew(column, out var value);
            return value;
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

        public static bool TryReadValue(IntPtr iter, int column, bool old, out object value)
        {
            value = null;
            if (iter == IntPtr.Zero)
                return false;

            SQLite3.Result rc;
            IntPtr valuePtr;
            if (old)
                rc = SQLite3.ChangesetOld(iter, column, out valuePtr);
            else
                rc = SQLite3.ChangesetNew(iter, column, out valuePtr);

            if (rc == SQLite3.Result.NotFound)
                return false;
            if (rc != SQLite3.Result.OK)
                throw SQLiteException.New(rc, "Failed to read changeset value");

            // sqlite3changeset_old/new return SQLITE_OK even when a value is
            // absent, with *ppValue == NULL. An explicit SQL NULL is a
            // non-NULL sqlite3_value object with type SQLITE_NULL.
            if (valuePtr == IntPtr.Zero)
                return false;

            switch (SQLite3.ValueType(valuePtr))
            {
                case 1: // SQLITE_INTEGER
                    value = SQLite3.ValueInt64(valuePtr);
                    return true;
                case 2: // SQLITE_FLOAT
                    value = SQLite3.ValueDouble(valuePtr);
                    return true;
                case 3: // SQLITE_TEXT
                    var text = SQLite3.ValueText16(valuePtr);
                    value = text == IntPtr.Zero
                        ? null
                        : Marshal.PtrToStringUni(text, SQLite3.ValueBytes16(valuePtr) / 2);
                    return true;
                case 4: // SQLITE_BLOB
                    var blobLength = SQLite3.ValueBytes(valuePtr);
                    if (blobLength == 0)
                    {
                        value = new byte[0];
                        return true;
                    }
                    var blob = SQLite3.ValueBlob(valuePtr);
                    if (blob == IntPtr.Zero)
                    {
                        value = null;
                        return true;
                    }
                    var data = new byte[blobLength];
                    Marshal.Copy(blob, data, 0, blobLength);
                    value = data;
                    return true;
                default: // SQLITE_NULL
                    value = null;
                    return true;
            }
        }

        public static object ReadValue(IntPtr iter, int column, bool old)
        {
            TryReadValue(iter, column, old, out var value);
            return value;
        }
    }
}

#endif
