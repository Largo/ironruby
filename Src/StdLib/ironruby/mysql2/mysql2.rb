# frozen_string_literal: true
#
# The mysql2 gem's C extension (mysql2/mysql2.so), provided by IronRuby itself.
#
# `gem install mysql2` cannot work here: the gem is a C extension over
# libmysqlclient.  What IronRuby ships instead is the gem's own Ruby, vendored
# unchanged from mysql2 0.5.7 (Src/StdLib/ironruby/mysql2.rb and mysql2/), on top
# of a C# implementation of the extension (Src/Libraries/Mysql2) that speaks the
# MySQL protocol over MySqlConnector, the MIT-licensed ADO.NET driver: it opens
# the connection (TCP or Unix socket, TLS, every authentication plugin,
# compression) and Mysql2::Client, Mysql2::Result and Mysql2::Statement do the
# rest the way the C extension does.
#
# A default gemspec in Src/StdLib/ruby/gems/4.0.0/specifications/default makes
# RubyGems agree that mysql2 0.5.7 is already installed, so `gem "mysql2"` in a
# Gemfile resolves against this and compiles nothing.  That is what lets
# ActiveRecord's mysql2 adapter and Sequel's connect.

load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Mysql2'

module Mysql2
  class Client
    # CLIENT_REMEMBER_OPTIONS (1 << 31) does not fit the 32-bit constants the C#
    # side declares.
    REMEMBER_OPTIONS = 2147483648
  end
end
