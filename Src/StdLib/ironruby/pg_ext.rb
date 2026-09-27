# frozen_string_literal: true
#
# The pg gem's C extension, provided by IronRuby itself.
#
# `gem install pg` cannot work here: pg is a C extension over libpq, and its binary
# gems are ELF/PE objects linked against CRuby.  IronRuby ships pg's own Ruby files
# unchanged (Src/StdLib/ironruby/pg.rb and pg/, from pg 1.6.3) on top of a C# port of
# the extension (Src/Libraries/Pg).  The port talks to PostgreSQL through Npgsql,
# with a thin libpq look-alike in between (PgConn.cs) - there is no libpq.
#
# pg.rb loads this file where it would load pg_ext.so.  What the C extension defines
# in C and is plain data or plain Ruby - the constants, the PG::Error hierarchy, the
# coder classes around their C functions - is defined here; the classes with state
# (PG::Connection, PG::Result, PG::Tuple, the coders and type maps) come from the
# assembly.
#
# A default gemspec in Src/StdLib/ruby/gems/4.0.0/specifications/default makes
# RubyGems agree that pg 1.6.3 is installed, so `gem "pg"` in a Gemfile resolves
# against this rather than against rubygems.org.

require 'socket'

load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Pg'

module PG
  # There is no native pg_ext.so and no bundled libpq.
  IS_BINARY_GEM = false

  module Constants
    CONNECTION_OK = 0
    CONNECTION_BAD = 1
    CONNECTION_STARTED = 2
    CONNECTION_MADE = 3
    CONNECTION_AWAITING_RESPONSE = 4
    CONNECTION_AUTH_OK = 5
    CONNECTION_SETENV = 6
    CONNECTION_SSL_STARTUP = 7
    CONNECTION_NEEDED = 8
    CONNECTION_CHECK_WRITABLE = 9
    CONNECTION_CONSUME = 10
    CONNECTION_GSS_STARTUP = 11
    CONNECTION_CHECK_TARGET = 12
    CONNECTION_CHECK_STANDBY = 13
    CONNECTION_ALLOCATED = 14

    PGRES_POLLING_READING = 1
    PGRES_POLLING_WRITING = 2
    PGRES_POLLING_FAILED = 0
    PGRES_POLLING_OK = 3

    PQTRANS_IDLE = 0
    PQTRANS_ACTIVE = 1
    PQTRANS_INTRANS = 2
    PQTRANS_INERROR = 3
    PQTRANS_UNKNOWN = 4

    PQERRORS_TERSE = 0
    PQERRORS_DEFAULT = 1
    PQERRORS_VERBOSE = 2
    PQERRORS_SQLSTATE = 3

    PQSHOW_CONTEXT_NEVER = 0
    PQSHOW_CONTEXT_ERRORS = 1
    PQSHOW_CONTEXT_ALWAYS = 2

    PQPING_OK = 0
    PQPING_REJECT = 1
    PQPING_NO_RESPONSE = 2
    PQPING_NO_ATTEMPT = 3

    INV_WRITE = 0x20000
    INV_READ = 0x40000
    SEEK_SET = 0
    SEEK_CUR = 1
    SEEK_END = 2

    PGRES_EMPTY_QUERY = 0
    PGRES_COMMAND_OK = 1
    PGRES_TUPLES_OK = 2
    PGRES_COPY_OUT = 3
    PGRES_COPY_IN = 4
    PGRES_BAD_RESPONSE = 5
    PGRES_NONFATAL_ERROR = 6
    PGRES_FATAL_ERROR = 7
    PGRES_COPY_BOTH = 8
    PGRES_SINGLE_TUPLE = 9
    PGRES_TUPLES_CHUNK = 12
    PGRES_PIPELINE_SYNC = 10
    PGRES_PIPELINE_ABORTED = 11

    PG_DIAG_SEVERITY = 83
    PG_DIAG_SEVERITY_NONLOCALIZED = 86
    PG_DIAG_SQLSTATE = 67
    PG_DIAG_MESSAGE_PRIMARY = 77
    PG_DIAG_MESSAGE_DETAIL = 68
    PG_DIAG_MESSAGE_HINT = 72
    PG_DIAG_STATEMENT_POSITION = 80
    PG_DIAG_INTERNAL_POSITION = 112
    PG_DIAG_INTERNAL_QUERY = 113
    PG_DIAG_CONTEXT = 87
    PG_DIAG_SOURCE_FILE = 70
    PG_DIAG_SOURCE_LINE = 76
    PG_DIAG_SOURCE_FUNCTION = 82
    PG_DIAG_SCHEMA_NAME = 115
    PG_DIAG_TABLE_NAME = 116
    PG_DIAG_COLUMN_NAME = 99
    PG_DIAG_DATATYPE_NAME = 100
    PG_DIAG_CONSTRAINT_NAME = 110

    PQ_PIPELINE_ON = 1
    PQ_PIPELINE_OFF = 0
    PQ_PIPELINE_ABORTED = 2

    INVALID_OID = 0
    InvalidOid = 0
    DEF_PGPORT = 5432
  end
  include Constants

  class Connection
    include PG::Constants

    # parse_connect_args(*args) for the C# connect_start, sync_connect and sync_ping.
    def self.__ir_parse_connect_args(args)
      parse_connect_args(*args)
    end
    private_class_method :__ir_parse_connect_args
  end

  class Result
    include Enumerable
    include PG::Constants
  end

  class Tuple
    include Enumerable
  end

  class CancelConnection
    include Enumerable
  end

  # --- pg_errors.c -------------------------------------------------------------------

  ERROR_CLASSES = {}

  class Error < StandardError
    alias error message
    attr_reader :connection
    attr_reader :result
  end
  class ServerError < Error; end
  class UnableToSend < Error; end
  class ConnectionBad < Error; end
  class InvalidResultStatus < Error; end
  class NoResultError < Error; end
  class InvalidChangeOfResultFields < Error; end

  # errorcodes.def: [class name, SQLSTATE of the base class or nil, SQLSTATEs]
  [
    ["SqlStatementNotYetComplete", nil, "03000", "03"],
    ["ConnectionException", nil, "08000", "08"],
    ["ConnectionDoesNotExist", "08", "08003"],
    ["ConnectionFailure", "08", "08006"],
    ["SqlclientUnableToEstablishSqlconnection", "08", "08001"],
    ["SqlserverRejectedEstablishmentOfSqlconnection", "08", "08004"],
    ["TransactionResolutionUnknown", "08", "08007"],
    ["ProtocolViolation", "08", "08P01"],
    ["TriggeredActionException", nil, "09000", "09"],
    ["FeatureNotSupported", nil, "0A000", "0A"],
    ["InvalidTransactionInitiation", nil, "0B000", "0B"],
    ["LocatorException", nil, "0F000", "0F"],
    ["LEInvalidSpecification", "0F", "0F001"],
    ["InvalidGrantor", nil, "0L000", "0L"],
    ["InvalidGrantOperation", "0L", "0LP01"],
    ["InvalidRoleSpecification", nil, "0P000", "0P"],
    ["DiagnosticsException", nil, "0Z000", "0Z"],
    ["StackedDiagnosticsAccessedWithoutActiveHandler", "0Z", "0Z002"],
    ["InvalidArgumentForXquery", nil, "10608", "10"],
    ["CaseNotFound", nil, "20000", "20"],
    ["CardinalityViolation", nil, "21000", "21"],
    ["DataException", nil, "22000", "22"],
    ["ArraySubscriptError", "22", "2202E"],
    ["CharacterNotInRepertoire", "22", "22021"],
    ["DatetimeFieldOverflow", "22", "22008"],
    ["DivisionByZero", "22", "22012"],
    ["ErrorInAssignment", "22", "22005"],
    ["EscapeCharacterConflict", "22", "2200B"],
    ["IndicatorOverflow", "22", "22022"],
    ["IntervalFieldOverflow", "22", "22015"],
    ["InvalidArgumentForLog", "22", "2201E"],
    ["InvalidArgumentForNtile", "22", "22014"],
    ["InvalidArgumentForNthValue", "22", "22016"],
    ["InvalidArgumentForPowerFunction", "22", "2201F"],
    ["InvalidArgumentForWidthBucketFunction", "22", "2201G"],
    ["InvalidCharacterValueForCast", "22", "22018"],
    ["InvalidDatetimeFormat", "22", "22007"],
    ["InvalidEscapeCharacter", "22", "22019"],
    ["InvalidEscapeOctet", "22", "2200D"],
    ["InvalidEscapeSequence", "22", "22025"],
    ["NonstandardUseOfEscapeCharacter", "22", "22P06"],
    ["InvalidIndicatorParameterValue", "22", "22010"],
    ["InvalidParameterValue", "22", "22023"],
    ["InvalidPrecedingOrFollowingSize", "22", "22013"],
    ["InvalidRegularExpression", "22", "2201B"],
    ["InvalidRowCountInLimitClause", "22", "2201W"],
    ["InvalidRowCountInResultOffsetClause", "22", "2201X"],
    ["InvalidTablesampleArgument", "22", "2202H"],
    ["InvalidTablesampleRepeat", "22", "2202G"],
    ["InvalidTimeZoneDisplacementValue", "22", "22009"],
    ["InvalidUseOfEscapeCharacter", "22", "2200C"],
    ["MostSpecificTypeMismatch", "22", "2200G"],
    ["NullValueNotAllowed", "22", "22004"],
    ["NullValueNoIndicatorParameter", "22", "22002"],
    ["NumericValueOutOfRange", "22", "22003"],
    ["SequenceGeneratorLimitExceeded", "22", "2200H"],
    ["StringDataLengthMismatch", "22", "22026"],
    ["StringDataRightTruncation", "22", "22001"],
    ["SubstringError", "22", "22011"],
    ["TrimError", "22", "22027"],
    ["UnterminatedCString", "22", "22024"],
    ["ZeroLengthCharacterString", "22", "2200F"],
    ["FloatingPointException", "22", "22P01"],
    ["InvalidTextRepresentation", "22", "22P02"],
    ["InvalidBinaryRepresentation", "22", "22P03"],
    ["BadCopyFileFormat", "22", "22P04"],
    ["UntranslatableCharacter", "22", "22P05"],
    ["NotAnXmlDocument", "22", "2200L"],
    ["InvalidXmlDocument", "22", "2200M"],
    ["InvalidXmlContent", "22", "2200N"],
    ["InvalidXmlComment", "22", "2200S"],
    ["InvalidXmlProcessingInstruction", "22", "2200T"],
    ["DuplicateJsonObjectKeyValue", "22", "22030"],
    ["InvalidArgumentForSqlJsonDatetimeFunction", "22", "22031"],
    ["InvalidJsonText", "22", "22032"],
    ["InvalidSqlJsonSubscript", "22", "22033"],
    ["MoreThanOneSqlJsonItem", "22", "22034"],
    ["NoSqlJsonItem", "22", "22035"],
    ["NonNumericSqlJsonItem", "22", "22036"],
    ["NonUniqueKeysInAJsonObject", "22", "22037"],
    ["SingletonSqlJsonItemRequired", "22", "22038"],
    ["SqlJsonArrayNotFound", "22", "22039"],
    ["SqlJsonMemberNotFound", "22", "2203A"],
    ["SqlJsonNumberNotFound", "22", "2203B"],
    ["SqlJsonObjectNotFound", "22", "2203C"],
    ["TooManyJsonArrayElements", "22", "2203D"],
    ["TooManyJsonObjectMembers", "22", "2203E"],
    ["SqlJsonScalarRequired", "22", "2203F"],
    ["SqlJsonItemCannotBeCastToTargetType", "22", "2203G"],
    ["IntegrityConstraintViolation", nil, "23000", "23"],
    ["RestrictViolation", "23", "23001"],
    ["NotNullViolation", "23", "23502"],
    ["ForeignKeyViolation", "23", "23503"],
    ["UniqueViolation", "23", "23505"],
    ["CheckViolation", "23", "23514"],
    ["ExclusionViolation", "23", "23P01"],
    ["InvalidCursorState", nil, "24000", "24"],
    ["InvalidTransactionState", nil, "25000", "25"],
    ["ActiveSqlTransaction", "25", "25001"],
    ["BranchTransactionAlreadyActive", "25", "25002"],
    ["HeldCursorRequiresSameIsolationLevel", "25", "25008"],
    ["InappropriateAccessModeForBranchTransaction", "25", "25003"],
    ["InappropriateIsolationLevelForBranchTransaction", "25", "25004"],
    ["NoActiveSqlTransactionForBranchTransaction", "25", "25005"],
    ["ReadOnlySqlTransaction", "25", "25006"],
    ["SchemaAndDataStatementMixingNotSupported", "25", "25007"],
    ["NoActiveSqlTransaction", "25", "25P01"],
    ["InFailedSqlTransaction", "25", "25P02"],
    ["IdleInTransactionSessionTimeout", "25", "25P03"],
    ["TransactionTimeout", "25", "25P04"],
    ["InvalidSqlStatementName", nil, "26000", "26"],
    ["TriggeredDataChangeViolation", nil, "27000", "27"],
    ["InvalidAuthorizationSpecification", nil, "28000", "28"],
    ["InvalidPassword", "28", "28P01"],
    ["DependentPrivilegeDescriptorsStillExist", nil, "2B000", "2B"],
    ["DependentObjectsStillExist", "2B", "2BP01"],
    ["InvalidTransactionTermination", nil, "2D000", "2D"],
    ["SqlRoutineException", nil, "2F000", "2F"],
    ["SREFunctionExecutedNoReturnStatement", "2F", "2F005"],
    ["SREModifyingSqlDataNotPermitted", "2F", "2F002"],
    ["SREProhibitedSqlStatementAttempted", "2F", "2F003"],
    ["SREReadingSqlDataNotPermitted", "2F", "2F004"],
    ["InvalidCursorName", nil, "34000", "34"],
    ["ExternalRoutineException", nil, "38000", "38"],
    ["EREContainingSqlNotPermitted", "38", "38001"],
    ["EREModifyingSqlDataNotPermitted", "38", "38002"],
    ["EREProhibitedSqlStatementAttempted", "38", "38003"],
    ["EREReadingSqlDataNotPermitted", "38", "38004"],
    ["ExternalRoutineInvocationException", nil, "39000", "39"],
    ["ERIEInvalidSqlstateReturned", "39", "39001"],
    ["ERIENullValueNotAllowed", "39", "39004"],
    ["ERIETriggerProtocolViolated", "39", "39P01"],
    ["ERIESrfProtocolViolated", "39", "39P02"],
    ["ERIEEventTriggerProtocolViolated", "39", "39P03"],
    ["SavepointException", nil, "3B000", "3B"],
    ["SEInvalidSpecification", "3B", "3B001"],
    ["InvalidCatalogName", nil, "3D000", "3D"],
    ["InvalidSchemaName", nil, "3F000", "3F"],
    ["TransactionRollback", nil, "40000", "40"],
    ["TRIntegrityConstraintViolation", "40", "40002"],
    ["TRSerializationFailure", "40", "40001"],
    ["TRStatementCompletionUnknown", "40", "40003"],
    ["TRDeadlockDetected", "40", "40P01"],
    ["SyntaxErrorOrAccessRuleViolation", nil, "42000", "42"],
    ["SyntaxError", "42", "42601"],
    ["InsufficientPrivilege", "42", "42501"],
    ["CannotCoerce", "42", "42846"],
    ["GroupingError", "42", "42803"],
    ["WindowingError", "42", "42P20"],
    ["InvalidRecursion", "42", "42P19"],
    ["InvalidForeignKey", "42", "42830"],
    ["InvalidName", "42", "42602"],
    ["NameTooLong", "42", "42622"],
    ["ReservedName", "42", "42939"],
    ["DatatypeMismatch", "42", "42804"],
    ["IndeterminateDatatype", "42", "42P18"],
    ["CollationMismatch", "42", "42P21"],
    ["IndeterminateCollation", "42", "42P22"],
    ["WrongObjectType", "42", "42809"],
    ["GeneratedAlways", "42", "428C9"],
    ["UndefinedColumn", "42", "42703"],
    ["UndefinedFunction", "42", "42883"],
    ["UndefinedTable", "42", "42P01"],
    ["UndefinedParameter", "42", "42P02"],
    ["UndefinedObject", "42", "42704"],
    ["DuplicateColumn", "42", "42701"],
    ["DuplicateCursor", "42", "42P03"],
    ["DuplicateDatabase", "42", "42P04"],
    ["DuplicateFunction", "42", "42723"],
    ["DuplicatePstatement", "42", "42P05"],
    ["DuplicateSchema", "42", "42P06"],
    ["DuplicateTable", "42", "42P07"],
    ["DuplicateAlias", "42", "42712"],
    ["DuplicateObject", "42", "42710"],
    ["AmbiguousColumn", "42", "42702"],
    ["AmbiguousFunction", "42", "42725"],
    ["AmbiguousParameter", "42", "42P08"],
    ["AmbiguousAlias", "42", "42P09"],
    ["InvalidColumnReference", "42", "42P10"],
    ["InvalidColumnDefinition", "42", "42611"],
    ["InvalidCursorDefinition", "42", "42P11"],
    ["InvalidDatabaseDefinition", "42", "42P12"],
    ["InvalidFunctionDefinition", "42", "42P13"],
    ["InvalidPstatementDefinition", "42", "42P14"],
    ["InvalidSchemaDefinition", "42", "42P15"],
    ["InvalidTableDefinition", "42", "42P16"],
    ["InvalidObjectDefinition", "42", "42P17"],
    ["WithCheckOptionViolation", nil, "44000", "44"],
    ["InsufficientResources", nil, "53000", "53"],
    ["DiskFull", "53", "53100"],
    ["OutOfMemory", "53", "53200"],
    ["TooManyConnections", "53", "53300"],
    ["ConfigurationLimitExceeded", "53", "53400"],
    ["ProgramLimitExceeded", nil, "54000", "54"],
    ["StatementTooComplex", "54", "54001"],
    ["TooManyColumns", "54", "54011"],
    ["TooManyArguments", "54", "54023"],
    ["ObjectNotInPrerequisiteState", nil, "55000", "55"],
    ["ObjectInUse", "55", "55006"],
    ["CantChangeRuntimeParam", "55", "55P02"],
    ["LockNotAvailable", "55", "55P03"],
    ["UnsafeNewEnumValueUsage", "55", "55P04"],
    ["OperatorIntervention", nil, "57000", "57"],
    ["QueryCanceled", "57", "57014"],
    ["AdminShutdown", "57", "57P01"],
    ["CrashShutdown", "57", "57P02"],
    ["CannotConnectNow", "57", "57P03"],
    ["DatabaseDropped", "57", "57P04"],
    ["IdleSessionTimeout", "57", "57P05"],
    ["SystemError", nil, "58000", "58"],
    ["IoError", "58", "58030"],
    ["UndefinedFile", "58", "58P01"],
    ["DuplicateFile", "58", "58P02"],
    ["FileNameTooLong", "58", "58P03"],
    ["ConfigFileError", nil, "F0000", "F0"],
    ["LockFileExists", "F0", "F0001"],
    ["FdwError", nil, "HV000", "HV"],
    ["FdwColumnNameNotFound", "HV", "HV005"],
    ["FdwDynamicParameterValueNeeded", "HV", "HV002"],
    ["FdwFunctionSequenceError", "HV", "HV010"],
    ["FdwInconsistentDescriptorInformation", "HV", "HV021"],
    ["FdwInvalidAttributeValue", "HV", "HV024"],
    ["FdwInvalidColumnName", "HV", "HV007"],
    ["FdwInvalidColumnNumber", "HV", "HV008"],
    ["FdwInvalidDataType", "HV", "HV004"],
    ["FdwInvalidDataTypeDescriptors", "HV", "HV006"],
    ["FdwInvalidDescriptorFieldIdentifier", "HV", "HV091"],
    ["FdwInvalidHandle", "HV", "HV00B"],
    ["FdwInvalidOptionIndex", "HV", "HV00C"],
    ["FdwInvalidOptionName", "HV", "HV00D"],
    ["FdwInvalidStringLengthOrBufferLength", "HV", "HV090"],
    ["FdwInvalidStringFormat", "HV", "HV00A"],
    ["FdwInvalidUseOfNullPointer", "HV", "HV009"],
    ["FdwTooManyHandles", "HV", "HV014"],
    ["FdwOutOfMemory", "HV", "HV001"],
    ["FdwNoSchemas", "HV", "HV00P"],
    ["FdwOptionNameNotFound", "HV", "HV00J"],
    ["FdwReplyHandle", "HV", "HV00K"],
    ["FdwSchemaNotFound", "HV", "HV00Q"],
    ["FdwTableNotFound", "HV", "HV00R"],
    ["FdwUnableToCreateExecution", "HV", "HV00L"],
    ["FdwUnableToCreateReply", "HV", "HV00M"],
    ["FdwUnableToEstablishConnection", "HV", "HV00N"],
    ["PlpgsqlError", nil, "P0000", "P0"],
    ["RaiseException", "P0", "P0001"],
    ["NoDataFound", "P0", "P0002"],
    ["TooManyRows", "P0", "P0003"],
    ["AssertFailure", "P0", "P0004"],
    ["InternalError", nil, "XX000", "XX"],
    ["DataCorrupted", "XX", "XX001"],
    ["IndexCorrupted", "XX", "XX002"],
  ].each do |name, base_code, *codes|
    base = base_code ? ERROR_CLASSES[base_code] : ServerError
    klass = const_set(name, Class.new(base))
    codes.each { |code| ERROR_CLASSES[code] = klass }
  end

  # --- pg_coder.c ----------------------------------------------------------------------

  class Coder
    TIMESTAMP_DB_UTC = 0x0
    TIMESTAMP_DB_LOCAL = 0x1
    TIMESTAMP_APP_UTC = 0x0
    TIMESTAMP_APP_LOCAL = 0x2
    FORMAT_ERROR_MASK = 0xc
    FORMAT_ERROR_TO_RAISE = 0x4
    FORMAT_ERROR_TO_STRING = 0x8
    FORMAT_ERROR_TO_PARTIAL = 0xc

    # Name of the coder or the corresponding data type (only used by #inspect).
    attr_accessor :name

    module BinaryFormatting
    end
  end

  class CompositeCoder
    attr_reader :elements_type
  end

  module TextEncoder; end
  module TextDecoder; end
  module BinaryEncoder; end
  module BinaryDecoder; end

  # pg_define_coder: a class under +nsp+ whose CFUNC constant names the C# function
  # instances of it (and of Ruby subclasses) are allocated with.
  def self.__ir_define_coder(name, cfunc, base, nsp)
    klass = Class.new(base)
    nsp.const_set(name, klass)
    if nsp.equal?(BinaryEncoder) || nsp.equal?(BinaryDecoder)
      klass.include(Coder::BinaryFormatting)
    end
    if nsp.equal?(BinaryEncoder) || nsp.equal?(TextEncoder)
      klass.send(:alias_method, :encode, :__pg_encode)
      klass.send(:public, :encode)
    end
    if nsp.equal?(BinaryDecoder) || nsp.equal?(TextDecoder)
      klass.send(:alias_method, :decode, :__pg_decode)
      klass.send(:public, :decode)
    end
    klass.const_set(:CFUNC, Coder.__pg_cfunc(cfunc).freeze)
    klass
  end
  private_class_method :__ir_define_coder

  # pg_text_encoder.c
  __ir_define_coder(:Boolean, :text_enc_boolean, SimpleEncoder, TextEncoder)
  __ir_define_coder(:Integer, :text_enc_integer, SimpleEncoder, TextEncoder)
  __ir_define_coder(:Float, :text_enc_float, SimpleEncoder, TextEncoder)
  __ir_define_coder(:String, :text_enc_string, SimpleEncoder, TextEncoder)
  __ir_define_coder(:Bytea, :text_enc_bytea, SimpleEncoder, TextEncoder)
  __ir_define_coder(:Identifier, :text_enc_identifier, SimpleEncoder, TextEncoder)
  __ir_define_coder(:Array, :text_enc_array, CompositeEncoder, TextEncoder)
  __ir_define_coder(:QuotedLiteral, :text_enc_quoted_literal, CompositeEncoder, TextEncoder)
  __ir_define_coder(:ToBase64, :text_enc_to_base64, CompositeEncoder, TextEncoder)

  class << TextEncoder
    private def init_numeric
      PG.require_bigdecimal_without_warning
      PG.send(:__ir_define_coder, :Numeric, :text_enc_numeric, SimpleEncoder, TextEncoder)
      nil
    end
  end

  # pg_text_decoder.c
  __ir_define_coder(:Boolean, :text_dec_boolean, SimpleDecoder, TextDecoder)
  __ir_define_coder(:Integer, :text_dec_integer, SimpleDecoder, TextDecoder)
  __ir_define_coder(:Float, :text_dec_float, SimpleDecoder, TextDecoder)
  __ir_define_coder(:String, :text_dec_string, SimpleDecoder, TextDecoder)
  __ir_define_coder(:Bytea, :text_dec_bytea, SimpleDecoder, TextDecoder)
  __ir_define_coder(:Identifier, :text_dec_identifier, SimpleDecoder, TextDecoder)
  __ir_define_coder(:Timestamp, :text_dec_timestamp, SimpleDecoder, TextDecoder)
  __ir_define_coder(:Array, :text_dec_array, CompositeDecoder, TextDecoder)
  __ir_define_coder(:FromBase64, :text_dec_from_base64, CompositeDecoder, TextDecoder)

  class << TextDecoder
    private def init_numeric
      PG.require_bigdecimal_without_warning
      PG.send(:__ir_define_coder, :Numeric, :text_dec_numeric, SimpleDecoder, TextDecoder)
      nil
    end

    private def init_inet
      require 'ipaddr'
      PG.send(:__ir_define_coder, :Inet, :text_dec_inet, SimpleDecoder, TextDecoder)
      nil
    end
  end

  # pg_binary_encoder.c
  __ir_define_coder(:Boolean, :bin_enc_boolean, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Int2, :bin_enc_int2, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Int4, :bin_enc_int4, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Int8, :bin_enc_int8, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Float4, :bin_enc_float4, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Float8, :bin_enc_float8, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:String, :bin_enc_string, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Bytea, :bin_enc_bytea, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Timestamp, :bin_enc_timestamp, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Date, :bin_enc_date, SimpleEncoder, BinaryEncoder)
  __ir_define_coder(:Array, :bin_enc_array, CompositeEncoder, BinaryEncoder)
  __ir_define_coder(:FromBase64, :bin_enc_from_base64, CompositeEncoder, BinaryEncoder)

  # pg_binary_decoder.c
  __ir_define_coder(:Boolean, :bin_dec_boolean, SimpleDecoder, BinaryDecoder)
  __ir_define_coder(:Integer, :bin_dec_integer, SimpleDecoder, BinaryDecoder)
  __ir_define_coder(:Float, :bin_dec_float, SimpleDecoder, BinaryDecoder)
  __ir_define_coder(:String, :bin_dec_string, SimpleDecoder, BinaryDecoder)
  __ir_define_coder(:Bytea, :bin_dec_bytea, SimpleDecoder, BinaryDecoder)
  __ir_define_coder(:Timestamp, :bin_dec_timestamp, SimpleDecoder, BinaryDecoder)
  __ir_define_coder(:Array, :bin_dec_array, CompositeDecoder, BinaryDecoder)
  __ir_define_coder(:ToBase64, :bin_dec_to_base64, CompositeDecoder, BinaryDecoder)

  class << BinaryDecoder
    private def init_date
      require 'date'
      PG.send(:__ir_define_coder, :Date, :bin_dec_date, SimpleDecoder, BinaryDecoder)
      nil
    end
  end

  # pg_copy_coder.c: the text CopyRow coders handle data with NUL bytes, so they are
  # binary-formatted even though they are text coders.
  __ir_define_coder(:CopyRow, :text_enc_copy_row, CopyEncoder, TextEncoder).include(Coder::BinaryFormatting)
  __ir_define_coder(:CopyRow, :bin_enc_copy_row, CopyEncoder, BinaryEncoder)
  __ir_define_coder(:CopyRow, :text_dec_copy_row, CopyDecoder, TextDecoder).include(Coder::BinaryFormatting)
  __ir_define_coder(:CopyRow, :bin_dec_copy_row, CopyDecoder, BinaryDecoder)

  # pg_record_coder.c
  __ir_define_coder(:Record, :text_enc_record, RecordEncoder, TextEncoder)
  __ir_define_coder(:Record, :text_dec_record, RecordDecoder, TextDecoder)
end
