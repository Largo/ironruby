/* ****************************************************************************
 *
 * IronRuby's pg gem: the glue between the libpq emulation (PgConn.cs) and Npgsql.
 *
 * The pg gem is shaped by libpq: parameters travel as bytes with an OID and a format
 * code the application chooses, result values come back as the bytes the server sent,
 * text or binary, and the application decodes them itself.  Npgsql is an ADO.NET
 * provider: it chooses the wire types and formats and hands back CLR values.  The two
 * converters below give the libpq shape back without leaving Npgsql's public plugin
 * API (the Npgsql.Internal converter/resolver types, which Npgsql marks experimental
 * but documents for type plugins):
 *
 *   PgRawParam  - a parameter that is written exactly as given: its bytes, in the text
 *                 or binary format it names, declared with the OID it names (0 lets the
 *                 server infer the type, as a NULL entry in PQexecParams' paramTypes).
 *   PgRawValue  - reads any result column as the bytes the server sent, in whichever
 *                 format the column was requested in.
 *
 * A few things libpq exposes have no public Npgsql API and are read by reflection from
 * the Npgsql version this is built against (see PgReflect): the transaction status of
 * the last ReadyForQuery, the backend's cancel key, the socket, the per-column metadata
 * of a RowDescription (table OID, attribute number, type size, format), the index of
 * the statement a batch reader is positioned on, and where a CopyData message ends.
 * Every accessor fails soft: a missing member degrades one answer, never the query.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

#pragma warning disable NPG9001 // Npgsql's converter plugin API is marked experimental
#pragma warning disable NPG9002

using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Npgsql.Internal;
using Npgsql.Internal.Postgres;

namespace IronRuby.StandardLibrary.Pg {

    /// <summary>A query parameter as libpq takes one: bytes, a format code and a type OID.</summary>
    internal sealed class PgRawParam {
        internal readonly uint Oid;
        internal readonly int Format;
        internal readonly byte[] Data;   // null is SQL NULL

        internal PgRawParam(uint oid, int format, byte[] data) {
            Oid = oid;
            Format = format;
            Data = data;
        }
    }

    /// <summary>A result value as the server sent it.</summary>
    internal sealed class PgRawValue {
        internal byte[] Data;
    }

    internal sealed class PgRawParamTextConverter : PgStreamingConverter<PgRawParam> {
        public PgRawParamTextConverter() : base(customDbNullPredicate: true) { }

        public override bool CanConvert(DataFormat format, out BufferRequirements bufferRequirements) {
            bufferRequirements = BufferRequirements.None;
            return format == DataFormat.Text;
        }

        protected override bool IsDbNullValue(PgRawParam value, ref object writeState) {
            return value.Data == null;
        }

        public override PgRawParam Read(PgReader reader) {
            throw new NotSupportedException();
        }

        public override ValueTask<PgRawParam> ReadAsync(PgReader reader, CancellationToken cancellationToken = default(CancellationToken)) {
            throw new NotSupportedException();
        }

        public override Size GetSize(SizeContext context, PgRawParam value, ref object writeState) {
            return value.Data.Length;
        }

        public override void Write(PgWriter writer, PgRawParam value) {
            writer.WriteBytes(value.Data);
        }

        public override ValueTask WriteAsync(PgWriter writer, PgRawParam value, CancellationToken cancellationToken = default(CancellationToken)) {
            return writer.WriteBytesAsync(value.Data, cancellationToken);
        }
    }

    internal sealed class PgRawParamBinaryConverter : PgStreamingConverter<PgRawParam> {
        public PgRawParamBinaryConverter() : base(customDbNullPredicate: true) { }

        public override bool CanConvert(DataFormat format, out BufferRequirements bufferRequirements) {
            bufferRequirements = BufferRequirements.None;
            return format == DataFormat.Binary;
        }

        protected override bool IsDbNullValue(PgRawParam value, ref object writeState) {
            return value.Data == null;
        }

        public override PgRawParam Read(PgReader reader) {
            throw new NotSupportedException();
        }

        public override ValueTask<PgRawParam> ReadAsync(PgReader reader, CancellationToken cancellationToken = default(CancellationToken)) {
            throw new NotSupportedException();
        }

        public override Size GetSize(SizeContext context, PgRawParam value, ref object writeState) {
            return value.Data.Length;
        }

        public override void Write(PgWriter writer, PgRawParam value) {
            writer.WriteBytes(value.Data);
        }

        public override ValueTask WriteAsync(PgWriter writer, PgRawParam value, CancellationToken cancellationToken = default(CancellationToken)) {
            return writer.WriteBytesAsync(value.Data, cancellationToken);
        }
    }

    /// <summary>Reads a column of any type, in either format, as its raw bytes.</summary>
    internal sealed class PgRawValueConverter : PgStreamingConverter<PgRawValue> {
        public override bool CanConvert(DataFormat format, out BufferRequirements bufferRequirements) {
            bufferRequirements = BufferRequirements.None;
            return true;
        }

        public override PgRawValue Read(PgReader reader) {
            var bytes = new byte[reader.CurrentRemaining];
            reader.ReadBytes(bytes);
            return new PgRawValue { Data = bytes };
        }

        public override ValueTask<PgRawValue> ReadAsync(PgReader reader, CancellationToken cancellationToken = default(CancellationToken)) {
            return new ValueTask<PgRawValue>(Read(reader));
        }

        public override Size GetSize(SizeContext context, PgRawValue value, ref object writeState) {
            throw new NotSupportedException();
        }

        public override void Write(PgWriter writer, PgRawValue value) {
            throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(PgWriter writer, PgRawValue value, CancellationToken cancellationToken = default(CancellationToken)) {
            throw new NotSupportedException();
        }
    }

    /// <summary>Picks the text or binary raw converter, and the OID, per parameter value.</summary>
    internal sealed class PgRawParamResolver : PgConverterResolver<PgRawParam> {
        private readonly PgRawParamTextConverter _text = new PgRawParamTextConverter();
        private readonly PgRawParamBinaryConverter _binary = new PgRawParamBinaryConverter();

        public override PgConverterResolution GetDefault(PgTypeId? pgTypeId) {
            return new PgConverterResolution(_text, pgTypeId ?? new PgTypeId(new Oid(0)));
        }

        public override PgConverterResolution? Get(PgRawParam value, PgTypeId? expectedPgTypeId) {
            uint oid = value != null ? value.Oid : 0;
            return new PgConverterResolution(value != null && value.Format == 1 ? (PgConverter)_binary : _text, new PgTypeId(new Oid(oid)));
        }
    }

    internal sealed class PgRawTypeInfoResolver : IPgTypeInfoResolver {
        private readonly PgRawParamResolver _paramResolver = new PgRawParamResolver();
        private readonly PgRawValueConverter _valueConverter = new PgRawValueConverter();

        public PgTypeInfo GetTypeInfo(Type type, DataTypeName? dataTypeName, PgSerializerOptions options) {
            if (type == typeof(PgRawParam)) {
                return new PgResolverTypeInfo(options, _paramResolver, null);
            }
            if (type == typeof(PgRawValue) && dataTypeName.HasValue) {
                return new PgTypeInfo(options, _valueConverter, new PgTypeId(dataTypeName.Value));
            }
            return null;
        }
    }

    internal sealed class PgRawTypeInfoResolverFactory : PgTypeInfoResolverFactory {
        public override IPgTypeInfoResolver CreateResolver() {
            return new PgRawTypeInfoResolver();
        }

        public override IPgTypeInfoResolver CreateArrayResolver() {
            return null;
        }
    }

    /// <summary>
    /// Npgsql members libpq has an equivalent for but Npgsql does not publish.  Looked up
    /// once; each accessor returns a neutral answer when its member is missing.
    /// </summary>
    internal static class PgReflect {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static readonly PropertyInfo _connectionConnector = typeof(NpgsqlConnection).GetProperty("Connector", Instance);
        private static readonly FieldInfo _readerRowDescription = typeof(NpgsqlDataReader).GetField("RowDescription", Instance);
        private static readonly PropertyInfo _readerStatementIndex = typeof(NpgsqlDataReader).GetProperty("StatementIndex", Instance);
        private static readonly PropertyInfo _batchCommand = typeof(NpgsqlBatch).GetProperty("Command", Instance);
        private static readonly FieldInfo _copyLeftInMessage = typeof(NpgsqlRawCopyStream).GetField("_leftToReadInDataMsg", Instance);

        private static PropertyInfo _connectorTransactionStatus;
        private static FieldInfo _connectorSocket;
        private static FieldInfo _connectorSecretKey;
        private static PropertyInfo _connectorReadBuffer;
        private static PropertyInfo _readBufferBytesLeft;
        private static PropertyInfo _rowDescriptionCount;
        private static PropertyInfo _rowDescriptionItem;
        private static PropertyInfo _fieldName, _fieldTypeOid, _fieldTableOid, _fieldColumnNumber, _fieldTypeSize, _fieldTypeModifier, _fieldFormat;

        internal static bool CanSplitCopyMessages {
            get { return _copyLeftInMessage != null; }
        }

        internal static object GetConnector(NpgsqlConnection connection) {
            try {
                return _connectionConnector != null ? _connectionConnector.GetValue(connection) : null;
            } catch (TargetInvocationException) {
                return null;
            }
        }

        /// <summary>The status byte of the last ReadyForQuery: 'I', 'T', 'E', or 0 when unknown.</summary>
        internal static char GetTransactionStatus(NpgsqlConnection connection) {
            object connector = GetConnector(connection);
            if (connector == null) {
                return '\0';
            }
            if (_connectorTransactionStatus == null) {
                _connectorTransactionStatus = connector.GetType().GetProperty("TransactionStatus", Instance);
            }
            if (_connectorTransactionStatus == null) {
                return '\0';
            }
            object value = _connectorTransactionStatus.GetValue(connector);
            return (char)Convert.ToInt32(value);
        }

        internal static Socket GetSocket(NpgsqlConnection connection) {
            object connector = GetConnector(connection);
            if (connector == null) {
                return null;
            }
            if (_connectorSocket == null) {
                _connectorSocket = connector.GetType().GetField("_socket", Instance);
            }
            return _connectorSocket != null ? _connectorSocket.GetValue(connector) as Socket : null;
        }

        internal static int GetBackendSecretKey(NpgsqlConnection connection) {
            object connector = GetConnector(connection);
            if (connector == null) {
                return 0;
            }
            if (_connectorSecretKey == null) {
                _connectorSecretKey = connector.GetType().GetField("_backendSecretKey", Instance);
            }
            if (_connectorSecretKey == null) {
                return 0;
            }
            object value = _connectorSecretKey.GetValue(connector);
            return value is int ? (int)value : 0;
        }

        /// <summary>Bytes Npgsql has read from the socket but not yet parsed.</summary>
        internal static int GetBufferedBytes(NpgsqlConnection connection) {
            object connector = GetConnector(connection);
            if (connector == null) {
                return 0;
            }
            if (_connectorReadBuffer == null) {
                _connectorReadBuffer = connector.GetType().GetProperty("ReadBuffer", Instance);
            }
            object buffer = _connectorReadBuffer != null ? _connectorReadBuffer.GetValue(connector) : null;
            if (buffer == null) {
                return 0;
            }
            if (_readBufferBytesLeft == null) {
                _readBufferBytesLeft = buffer.GetType().GetProperty("ReadBytesLeft", Instance);
            }
            object left = _readBufferBytesLeft != null ? _readBufferBytesLeft.GetValue(buffer) : null;
            return left is int ? (int)left : 0;
        }

        internal static int GetStatementIndex(NpgsqlDataReader reader) {
            if (_readerStatementIndex == null) {
                return -1;
            }
            object value = _readerStatementIndex.GetValue(reader);
            return value is int ? (int)value : -1;
        }

        internal static void SetAllResultTypesAreUnknown(NpgsqlBatch batch, bool value) {
            if (_batchCommand != null) {
                var command = _batchCommand.GetValue(batch) as NpgsqlCommand;
                if (command != null) {
                    command.AllResultTypesAreUnknown = value;
                }
            }
        }

        /// <summary>Bytes of the current CopyData message still to be read, or -1 when unknown.</summary>
        internal static int GetCopyBytesLeftInMessage(NpgsqlRawCopyStream stream) {
            if (_copyLeftInMessage == null) {
                return -1;
            }
            object value = _copyLeftInMessage.GetValue(stream);
            return value is int ? (int)value : -1;
        }

        /// <summary>
        /// The RowDescription of the result set the reader is positioned on, as libpq's
        /// PGresAttDesc array.  Falls back to the public reader API for the name and type.
        /// </summary>
        internal static PgField[] GetFields(NpgsqlDataReader reader, bool textRequested) {
            int count = reader.FieldCount;
            var fields = new PgField[count];
            object description = _readerRowDescription != null ? _readerRowDescription.GetValue(reader) : null;
            for (int i = 0; i < count; i++) {
                var field = new PgField();
                object fd = null;
                if (description != null) {
                    if (_rowDescriptionItem == null) {
                        _rowDescriptionItem = description.GetType().GetProperty("Item", Instance, null, null, new[] { typeof(int) }, null);
                    }
                    if (_rowDescriptionItem != null) {
                        fd = _rowDescriptionItem.GetValue(description, new object[] { i });
                    }
                }
                if (fd != null) {
                    if (_fieldName == null) {
                        Type t = fd.GetType();
                        _fieldName = t.GetProperty("Name", Instance);
                        _fieldTypeOid = t.GetProperty("TypeOID", Instance);
                        _fieldTableOid = t.GetProperty("TableOID", Instance);
                        _fieldColumnNumber = t.GetProperty("ColumnAttributeNumber", Instance);
                        _fieldTypeSize = t.GetProperty("TypeSize", Instance);
                        _fieldTypeModifier = t.GetProperty("TypeModifier", Instance);
                        _fieldFormat = t.GetProperty("DataFormat", Instance);
                    }
                    field.Name = _fieldName != null ? (string)_fieldName.GetValue(fd) : reader.GetName(i);
                    field.TypeOid = _fieldTypeOid != null ? (uint)_fieldTypeOid.GetValue(fd) : reader.GetDataTypeOID(i);
                    field.TableOid = _fieldTableOid != null ? (uint)_fieldTableOid.GetValue(fd) : 0;
                    field.ColumnId = _fieldColumnNumber != null ? (short)_fieldColumnNumber.GetValue(fd) : 0;
                    field.TypLen = _fieldTypeSize != null ? (short)_fieldTypeSize.GetValue(fd) : -1;
                    field.TypMod = _fieldTypeModifier != null ? (int)_fieldTypeModifier.GetValue(fd) : -1;
                    if (_fieldFormat != null) {
                        field.Format = Convert.ToInt32(_fieldFormat.GetValue(fd)) == (int)DataFormat.Binary ? 1 : 0;
                    } else {
                        field.Format = textRequested ? 0 : 1;
                    }
                } else {
                    field.Name = reader.GetName(i);
                    field.TypeOid = reader.GetDataTypeOID(i);
                    field.TypLen = -1;
                    field.TypMod = -1;
                    field.Format = textRequested ? 0 : 1;
                }
                fields[i] = field;
            }
            return fields;
        }
    }

    /// <summary>
    /// One NpgsqlDataSource per distinct connection string, each with the raw
    /// converters registered.  Pooling is off in every string built by PgConnInfo, so a
    /// data source hands out a new physical connection per open, as libpq does; sharing
    /// the source only shares the type-resolver setup.
    /// </summary>
    internal static class PgDataSources {
        private static readonly ConcurrentDictionary<string, NpgsqlDataSource> _sources = new ConcurrentDictionary<string, NpgsqlDataSource>();

        static PgDataSources() {
            // libpq sends the query text as given; Npgsql would otherwise parse it for
            // named placeholders and split it on semicolons.  PgConn does its own
            // splitting, the way the server would split a simple Query.
            AppContext.SetSwitch("Npgsql.EnableSqlRewriting", false);
        }

        internal static NpgsqlDataSource Get(string connectionString) {
            return _sources.GetOrAdd(connectionString, cs => {
                var builder = new NpgsqlDataSourceBuilder(cs);
                builder.AddTypeInfoResolverFactory(new PgRawTypeInfoResolverFactory());
                return builder.Build();
            });
        }

        internal static void Initialize() {
            // Touching the static constructor sets the rewriting switch before any Npgsql
            // command type is initialized.
        }
    }
}
