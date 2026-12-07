// CDK runs in a single Node.js process through jsii, which isn't safe to call from several
// test classes at once.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
