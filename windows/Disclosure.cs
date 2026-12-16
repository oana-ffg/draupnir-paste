using System;

namespace Draupnir;

internal static class Disclosure
{
    // A warning lets non-secret recovery continue. For protected windows, propagate
    // the failure before populating the view or retrieving private content.
    internal static string? Check(bool sensitive, Action protect)
    {
        try { protect(); return null; }
        catch (InvalidOperationException ex) when (!sensitive) { return ex.Message; }
    }
}
