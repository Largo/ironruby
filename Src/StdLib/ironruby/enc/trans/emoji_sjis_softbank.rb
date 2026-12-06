# frozen_string_literal: true
# MRI builds its transcoders as loadable libraries, enc/trans/emoji_sjis_softbank.so among them, and code
# that needs one before its first use requires it by name (CRuby's test_require does
# require 'enc/trans/single_byte'). IronRuby's transcoders are built in and always there,
# so loading this one has nothing left to do.
