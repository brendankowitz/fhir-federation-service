using System.Reflection;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// Makes a frame of a chosen kind over chosen bytes. The public builders cannot give one byte string two kinds, and a
/// few tests need exactly that to show the kind and the class byte separate identifiers; the constructor is private.
/// </summary>
internal static class RawPlacementFrame
{
    private static readonly ConstructorInfo Constructor = typeof(PlacementFrame)
        .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, [typeof(PlacementFrameKind), typeof(byte[])])!;

    internal static PlacementFrame Create(PlacementFrameKind kind, byte[] bytes) =>
        (PlacementFrame)Constructor.Invoke([kind, bytes]);
}
