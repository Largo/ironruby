require "prism"
# Methods with a block parameter, classified by how the body uses it.
CALLS = %i[call yield [] ===].freeze
stats = Hash.new(0)
examples = Hash.new { |h, k| h[k] = [] }
ARGV.each do |path|
  Prism.parse_file(path).value.breadth_first_search { false } rescue nil
  walk = lambda do |node, &blk|
    blk.(node)
    node.compact_child_nodes.each { |c| walk.(c, &blk) }
  end
  # the names a parameter list binds, destructured ones included
  walk_names = lambda do |ps|
    names = []
    # not into a default's expression: `|x = ->(b) { b }|' binds x, and that b is the lambda's
    bound = lambda do |n|
      names << n.name if n.respond_to?(:name) && n.class.name.end_with?("ParameterNode", "TargetNode")
      n.compact_child_nodes.each { |c| bound.(c) unless (n.is_a?(Prism::OptionalParameterNode) || n.is_a?(Prism::OptionalKeywordParameterNode)) && c.equal?(n.value) }
    end
    bound.(ps)
    names
  end
  walk.(Prism.parse_file(path).value) do |d|
    next unless d.is_a?(Prism::DefNode) && d.parameters&.block&.name
    name = d.parameters.block.name
    kinds = []
    uses_yield = false
    # the parameter defaults too: `def m(a = yield, &b)' uses its block
    [d.parameters, d.body].compact.each do |part|
      # not into a method defined inside, whose yield is its own: `def outer(x = (def inner; yield; end), &b)',
      # but into its receiver, which the outer method evaluates: `def (yield).inner'
      scan = lambda do |n|
        uses_yield ||= n.is_a?(Prism::YieldNode) || n.is_a?(Prism::SuperNode) || n.is_a?(Prism::ForwardingSuperNode)
        n.compact_child_nodes.each { |c| c.is_a?(Prism::DefNode) ? (scan.(c.receiver) if c.receiver) : scan.(c) }
      end
      scan.(part)
    end
    parents = {}
    walk2 = lambda do |n, parent|
      return unless n
      parents[n] = parent
      n.compact_child_nodes.each { |c| walk2.(c, n) }
    end
    walk2.(d.body, d)
    # a block or lambda with a parameter or block-local of that name has another variable: `[1].each { |b| b }'
    shadowed = lambda do |n|
      q = parents[n]
      while q && !q.equal?(d)
        return true if (q.is_a?(Prism::BlockNode) || q.is_a?(Prism::LambdaNode)) && q.parameters.is_a?(Prism::BlockParametersNode) &&
          ((q.parameters.parameters && walk_names.(q.parameters.parameters).include?(name)) || q.parameters.locals.any? { |l| l.name == name })
        q = parents[q]
      end
      false
    end
    parents.each_key do |n|
      next unless n.is_a?(Prism::LocalVariableReadNode) && n.name == name && !shadowed.(n)
      p = parents[n]
      kind =
        if p.is_a?(Prism::BlockArgumentNode) then :pass
        elsif p.is_a?(Prism::CallNode) && p.receiver.equal?(n) && CALLS.include?(p.name) && p.block.nil? then :call
        elsif (p.is_a?(Prism::IfNode) || p.is_a?(Prism::UnlessNode)) && p.predicate.equal?(n) then :test
        elsif p.is_a?(Prism::CallNode) && p.name == :! && p.receiver.equal?(n) then :test
        else :other
        end
      # inside a nested block literal (a closure read: the method keeps its scope)
      q = p; nested = false
      while q && !q.equal?(d)
        nested = true if q.is_a?(Prism::BlockNode) || q.is_a?(Prism::LambdaNode)
        q = parents[q]
      end
      kinds << (nested && kind != :other ? :"#{kind}_nested" : kind)
    end
    parents.each_key { |n| kinds << :assign if n.is_a?(Prism::LocalVariableWriteNode) && n.name == name && !shadowed.(n) }
    k = if uses_yield then "yields/super"
        elsif kinds.empty? then "unused"
        elsif (kinds - [:pass]).empty? then "only passed (taken since perf/passedblock)"
        elsif (kinds - [:pass, :test]).empty? then "passed and tested only, in the body itself (step 1: no guard)"
        elsif (kinds - [:pass, :call, :test]).empty? then "also called, in the body itself (step 2: the Proc guard)"
        elsif (kinds - [:pass, :call, :test, :pass_nested, :call_nested, :test_nested]).empty? then "passed/called/tested, some inside a nested block (keeps its scope)"
        else "escapes (other use)"
        end
    stats[k] += 1
    examples[k] << "#{File.basename(path)}:#{d.location.start_line} #{d.name}" if examples[k].size < (ENV["ALL"] ? 999 : 6)
  end
end
stats.sort_by { -_2 }.each { |k, v| puts "%5d  %s" % [v, k]; puts "         " + examples[k].join(", ") }
