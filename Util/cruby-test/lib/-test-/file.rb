# frozen_string_literal: true
# ext/-test-/file in Ruby, as far as it can be. Fs.fsname and Fs.noatime? read the file system
# a path is on, here from /proc/self/mounts where there is one (nil otherwise, as the C
# extension answers without statfs). NewlineConv opens a file the way rb_file_open and
# rb_io_fdopen do, which File.open and File.for_fd do too. Stat reads a struct stat through
# the C API, which IronRuby does not have: it raises NotImplementedError.
module Bug
  module File
    module Fs
      def self.__mount__(path)
        # the kernel writes a space, tab, newline or backslash in a mount point as \040 and so on
        mounts = ::File.read("/proc/self/mounts").lines.map do |line|
          fields = line.split
          fields[1] = fields[1].gsub(/\\([0-7]{3})/) { $1.to_i(8).chr }
          fields
        end rescue (return nil)
        path = ::File.realpath(path)
        mounts.select { |_, dir, *| path == dir || path.start_with?(dir.end_with?("/") ? dir : "#{dir}/") }
              .max_by { |_, dir, *| dir.size }
      end

      def self.fsname(path)
        __mount__(path)&.[](2)
      end

      def self.noatime?(path)
        mount = __mount__(path) or return nil
        mount[3].split(",").include?("noatime")
      end
    end

    module NewlineConv
      def self.__mode__(read_or_write, binary_or_text)
        mode = case read_or_write
               when :read then "r"
               when :write then "w"
               else raise ArgumentError, "read_or_write param must be :read or :write"
               end
        case binary_or_text
        when :binary then mode + "b"
        when :text then mode
        else raise ArgumentError, "binary_or_text param must be :binary or :text"
        end
      end

      # rb_file_open(filename, "r"/"w"/"rb"/"wb")
      def self.rb_file_open(filename, read_or_write, binary_or_text)
        ::File.open(filename.to_str, __mode__(read_or_write, binary_or_text))
      end

      # rb_io_fdopen(rb_cloexec_open(filename, O_RDONLY/O_WRONLY (| O_BINARY), 0), omode, filename):
      # the file is not created or truncated, and no "b" reaches the IO's mode. IO.sysopen's
      # descriptor is close-on-exec, as rb_cloexec_open's is.
      def self.rb_io_fdopen(filename, read_or_write, binary_or_text)
        mode = __mode__(read_or_write, binary_or_text)
        flags = (mode.start_with?("w") ? ::File::WRONLY : ::File::RDONLY)
        flags |= ::File::BINARY if mode.end_with?("b") && ::File::BINARY != 0
        # StringValueCStr converts filename once, and a String (a subclass's included) not at all: the macro stores
        # what rb_string_value answers back in the variable, which the second use (the IO's path) then reads
        path = ::String === filename ? filename : filename.to_str
        fd = begin
          IO.sysopen(path, flags, 0)
        rescue SystemCallError
          raise IOError, "failed to open the file"
        end
        ::File.for_fd(fd, flags, path: path)
      end
    end

    module Stat
      %i[stat lstat].each do |name|
        define_singleton_method(name) { |*| raise NotImplementedError, "Bug::File::Stat.#{name} calls CRuby's C API" }
      end
    end
  end
end
