/*
 * Copyright (c) PeroPeroGames Co., Ltd.
 *
 * Native bindings for the SQLite session extension.
 * Requires SQLITE_ENABLE_SESSION + SQLITE_ENABLE_PREUPDATE_HOOK.
 *
 * The native SQLite library must be compiled with:
 *   -DSQLITE_ENABLE_SESSION
 *   -DSQLITE_ENABLE_PREUPDATE_HOOK
 *
 * Without those two switches the entry points below do not exist and any
 * call into this file will fail with EntryPointNotFoundException.
 *
 * Enabled on platforms whose shipped SQLCipher build has the session
 * extension (Windows, Linux, Android, iOS, tvOS, macOS and WebGL).
 * visionOS is excluded until its native library is rebuilt.
 */

#if !USE_CSHARP_SQLITE && !USE_WP8_NATIVE_SQLITE && !USE_SQLITEPCL_RAW && !UNITY_VISIONOS

using System;
using System.Runtime.InteropServices;

// Names mirror the native SQLite API and the folder layout used by the rest of
// this package, so the ReSharper naming defaults do not apply here.
// ReSharper disable InconsistentNaming
// ReSharper disable once CheckNamespace
namespace SQLite
{
    /// <summary>
    /// Operation of a single row inside a changeset.
    /// The values match the SQLite opcodes stored in the changeset payload.
    /// </summary>
    public enum SQLiteChangeSetOperation
    {
        Delete = 9,
        Insert = 18,
        Update = 23,
    }

    /// <summary>
    /// Conflict kind reported by <c>sqlite3changeset_apply()</c>.
    /// </summary>
    public enum SQLiteChangeSetConflictType
    {
        Data = 1,
        NotFound = 2,
        Conflict = 3,
        Constraint = 4,
        ForeignKey = 5,
    }

    /// <summary>
    /// Action returned from a conflict handler.
    /// </summary>
    public enum SQLiteChangeSetConflictAction
    {
        Omit = 0,
        Replace = 1,
        Abort = 2,
    }

    /// <summary>Callback used by <c>sqlite3session_table_filter()</c>.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int SQLiteSessionTableFilterCallback(IntPtr pCtx, IntPtr zTab);

    /// <summary>Callback used by the table filter of <c>sqlite3changeset_apply()</c>.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int SQLiteChangeSetTableFilterCallback(IntPtr pCtx, IntPtr zTab);

    /// <summary>Callback used by <c>sqlite3changeset_apply()</c> to resolve conflicts.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int SQLiteChangeSetConflictCallback(IntPtr pCtx, int eConflict, IntPtr pIter);

    public static partial class SQLite3
    {
        // ---------------------------------------------------------------
        // Session
        // ---------------------------------------------------------------

        [DllImport(LibraryPath, EntryPoint = "sqlite3session_create", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result SessionCreate(IntPtr db, [MarshalAs(UnmanagedType.LPStr)] string zDb, out IntPtr ppSession);

        [DllImport(LibraryPath, EntryPoint = "sqlite3session_attach", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result SessionAttach(IntPtr session, [MarshalAs(UnmanagedType.LPStr)] string zTab);

        /// <summary>Attaches every table (passes NULL to sqlite3session_attach).</summary>
        [DllImport(LibraryPath, EntryPoint = "sqlite3session_attach", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result SessionAttachAll(IntPtr session, IntPtr zTab);

        [DllImport(LibraryPath, EntryPoint = "sqlite3session_table_filter", CallingConvention = CallingConvention.Cdecl)]
        public static extern void SessionTableFilter(IntPtr session, SQLiteSessionTableFilterCallback xFilter, IntPtr pCtx);

        [DllImport(LibraryPath, EntryPoint = "sqlite3session_changeset", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result SessionChangeset(IntPtr session, out int pnChangeset, out IntPtr ppChangeset);

        [DllImport(LibraryPath, EntryPoint = "sqlite3session_isempty", CallingConvention = CallingConvention.Cdecl)]
        public static extern int SessionIsEmpty(IntPtr session);

        [DllImport(LibraryPath, EntryPoint = "sqlite3session_enable", CallingConvention = CallingConvention.Cdecl)]
        public static extern void SessionEnable(IntPtr session, int bEnable);

        [DllImport(LibraryPath, EntryPoint = "sqlite3session_delete", CallingConvention = CallingConvention.Cdecl)]
        public static extern void SessionDelete(IntPtr session);

        [DllImport(LibraryPath, EntryPoint = "sqlite3session_diff", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result SessionDiff(IntPtr session, [MarshalAs(UnmanagedType.LPStr)] string zFromDb, [MarshalAs(UnmanagedType.LPStr)] string zTbl, out IntPtr pzErrMsg);

        // ---------------------------------------------------------------
        // Changeset apply
        // ---------------------------------------------------------------

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_apply", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetApply(IntPtr db, int nChangeset, IntPtr pChangeset, SQLiteChangeSetTableFilterCallback xFilter, SQLiteChangeSetConflictCallback xConflict, IntPtr pCtx);

        // ---------------------------------------------------------------
        // Changeset iterator
        // ---------------------------------------------------------------

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_start", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetStart(out IntPtr ppIter, int nChangeset, IntPtr pChangeset);

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_next", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetNext(IntPtr pIter);

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_op", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetOp(IntPtr pIter, out IntPtr pzTab, out int pnCol, out int pOp, out int pbIndirect);

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_old", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetOld(IntPtr pIter, int iVal, out IntPtr ppValue);

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_new", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetNew(IntPtr pIter, int iVal, out IntPtr ppValue);

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_pk", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetPk(IntPtr pIter, out IntPtr pabPk, out int pnCol);

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_finalize", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetFinalize(IntPtr pIter);

        [DllImport(LibraryPath, EntryPoint = "sqlite3changeset_invert", CallingConvention = CallingConvention.Cdecl)]
        public static extern Result ChangesetInvert(int nChangeset, IntPtr pChangeset, out int pnOut, out IntPtr ppOut);

        // ---------------------------------------------------------------
        // sqlite3_value accessors (used to read old/new row values)
        // ---------------------------------------------------------------

        [DllImport(LibraryPath, EntryPoint = "sqlite3_value_type", CallingConvention = CallingConvention.Cdecl)]
        public static extern int ValueType(IntPtr pValue);

        [DllImport(LibraryPath, EntryPoint = "sqlite3_value_int64", CallingConvention = CallingConvention.Cdecl)]
        public static extern long ValueInt64(IntPtr pValue);

        [DllImport(LibraryPath, EntryPoint = "sqlite3_value_double", CallingConvention = CallingConvention.Cdecl)]
        public static extern double ValueDouble(IntPtr pValue);

        [DllImport(LibraryPath, EntryPoint = "sqlite3_value_text16", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr ValueText16(IntPtr pValue);

        [DllImport(LibraryPath, EntryPoint = "sqlite3_value_bytes16", CallingConvention = CallingConvention.Cdecl)]
        public static extern int ValueBytes16(IntPtr pValue);

        [DllImport(LibraryPath, EntryPoint = "sqlite3_value_blob", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr ValueBlob(IntPtr pValue);

        [DllImport(LibraryPath, EntryPoint = "sqlite3_value_bytes", CallingConvention = CallingConvention.Cdecl)]
        public static extern int ValueBytes(IntPtr pValue);
    }
}

#endif
