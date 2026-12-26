namespace StreamOrchestra.Tests;

// WindowChrome adds and removes handlers on shared WPF property descriptors, even
// across STA dispatchers. Group tests that open these windows unless their
// collection already disables parallelization (Multiview desktop, Recording schedule windows).
[CollectionDefinition(nameof(WindowChromeCollection))]
public sealed class WindowChromeCollection;
