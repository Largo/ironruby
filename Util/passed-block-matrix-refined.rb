# The refinement rows of Util/passed-block-matrix.rb (required by it, last): a file that refines Proc or uses a refinement
# is compiled with refinements in mind, and its literal blocks are never made again, so these rows live apart from the
# others, whose literals must be.
module KeepingCall
  refine Proc do
    def call(*a) = ($refined_kept << self; super)
  end
end
$refined_kept = []
class RefinedPass
  using KeepingCall
  def call1(x, &b) = b.call(x)
end
t('called: a refinement of Proc#call that keeps the Proc') {
  rp = RefinedPass.new
  callr = Object.new
  def callr.go(rp, n) = rp.call1(n) { |x| [x, n] }
  N.times { |i| callr.go(rp, i) }
  [$refined_kept.size, $refined_kept.values_at(0, 1, 1500, -1).map { |b| b.call(0) }, $refined_kept.map(&:object_id).uniq.size]
}
