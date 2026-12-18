using FluentAssertions;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Scene;
using NoireLib.Helpers;
using System;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// The arithmetic behind anchoring, trigger volumes and the gaze measure: a hand-moved anchored object keeps its
/// place, a character is inside a box when its body is, and an object larger than the screen is still measured whole.
/// </summary>
public class Draw3DAnchorAndTriggerTests
{
    private static void ShouldBeClose(Vector3 actual, Vector3 expected, float tolerance = 1e-4f)
        => Vector3.Distance(actual, expected).Should().BeLessThan(tolerance, $"{actual} should be {expected}");

    private static void ShouldBeClose(Quaternion actual, Quaternion expected)
        => MathF.Abs(Quaternion.Dot(Quaternion.Normalize(actual), Quaternion.Normalize(expected))).Should().BeApproximately(1f, 1e-4f);

    [Fact]
    public void Follow_PlacesTheOffsetInTheFollowedFrame()
    {
        var frameRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var options = new FollowOptions { Offset = new Vector3(0f, 1f, 2f) };

        FollowMath.Place(options, new Vector3(10f, 0f, 0f), frameRotation, out var position, out var rotation);

        // Forward (+Z) turned a quarter turn about Y points along +X.
        ShouldBeClose(position, new Vector3(12f, 1f, 0f));
        ShouldBeClose(rotation, frameRotation);
    }

    [Fact]
    public void Follow_WithoutRotation_KeepsTheOffsetWorldAligned()
    {
        var own = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.4f);
        var options = new FollowOptions { Offset = new Vector3(0f, 1f, 2f), Rotation = own, FollowRotation = false };

        FollowMath.Place(options, new Vector3(10f, 0f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.2f), out var position, out var rotation);

        ShouldBeClose(position, new Vector3(10f, 1f, 2f));
        ShouldBeClose(rotation, own);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHandMovedNode_StaysWhereItWasPut_AndKeepsFollowing(bool followRotation)
    {
        var framePosition = new Vector3(3f, 1f, -2f);
        var frameRotation = Quaternion.CreateFromYawPitchRoll(0.7f, 0.2f, -0.1f);
        var options = new FollowOptions { Offset = new Vector3(0.5f, 0f, 0f), FollowRotation = followRotation };

        // The gizmo left it here.
        var movedTo = new Vector3(4f, 2.5f, -1f);
        var turnedTo = Quaternion.CreateFromYawPitchRoll(-1.1f, 0.3f, 0.6f);
        var absorbed = FollowMath.Absorb(options, framePosition, frameRotation, movedTo, turnedTo);

        FollowMath.Place(absorbed, framePosition, frameRotation, out var position, out var rotation);
        ShouldBeClose(position, movedTo);
        ShouldBeClose(rotation, turnedTo);
        absorbed.Bone.Should().Be(options.Bone);

        // The followed frame moves on: the node goes with it, by the same offset.
        var later = framePosition + new Vector3(5f, 0f, 0f);
        FollowMath.Place(absorbed, later, frameRotation, out var next, out _);
        ShouldBeClose(next, movedTo + new Vector3(5f, 0f, 0f));
    }

    [Fact]
    public void TheBody_IsTheClientsCollisionSphereAboveTheFeet()
    {
        CharacterBodyHelper.Radius.Should().Be(0.5f);
        CharacterBodyHelper.Height.Should().Be(1.51f);
    }

    [Fact]
    public void ACharacter_IsInsideWhenItsBodyIs()
    {
        // A 2 x 2 x 2 box resting on the ground at the origin.
        var box = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(0f, 1f, 0f);

        TriggerMath.BodyInsideBox(in box, new Vector3(0f, 0f, 0f), 1.51f, 0f).Should().BeTrue();
        TriggerMath.BodyInsideBox(in box, new Vector3(1.2f, 0f, 0f), 1.51f, 0f).Should().BeFalse("the dot is past the side");
        TriggerMath.BodyInsideBox(in box, new Vector3(1.2f, 0f, 0f), 1.51f, 0.5f).Should().BeTrue("the capsule reaches it");
        TriggerMath.BodyInsideBox(in box, new Vector3(1.6f, 0f, 0f), 1.51f, 0.5f).Should().BeFalse();
    }

    [Fact]
    public void TheBody_ReachesABoxAboveTheFeet_ButNotOneAboveTheHead()
    {
        var atChest = Matrix4x4.CreateScale(2f, 0.4f, 2f) * Matrix4x4.CreateTranslation(0f, 1.2f, 0f);
        var overhead = Matrix4x4.CreateScale(2f, 0.4f, 2f) * Matrix4x4.CreateTranslation(0f, 2f, 0f);

        TriggerMath.BodyInsideBox(in atChest, Vector3.Zero, 1.51f, 0f).Should().BeTrue("the feet are below it but the body passes through");
        TriggerMath.BodyInsideBox(in overhead, Vector3.Zero, 1.51f, 0f).Should().BeFalse();
    }

    [Fact]
    public void ATurnedAndScaledBox_IsTestedInItsOwnSpace()
    {
        // 6 long, 1 wide, turned a quarter turn: long along Z in the world.
        var box = Matrix4x4.CreateScale(6f, 2f, 1f) * Matrix4x4.CreateRotationY(MathF.PI / 2f) * Matrix4x4.CreateTranslation(0f, 1f, 0f);

        TriggerMath.BodyInsideBox(in box, new Vector3(0f, 0f, 2.5f), 1.51f, 0f).Should().BeTrue();
        TriggerMath.BodyInsideBox(in box, new Vector3(2.5f, 0f, 0f), 1.51f, 0f).Should().BeFalse();
    }

    [Fact]
    public void Padding_GrowsTheBoxOnEverySide()
    {
        var box = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(0f, 1f, 0f);
        var padded = TriggerMath.Pad(in box, 1f);

        TriggerMath.BodyInsideBox(in box, new Vector3(1.8f, 0f, 0f), 1.51f, 0f).Should().BeFalse();
        TriggerMath.BodyInsideBox(in padded, new Vector3(1.8f, 0f, 0f), 1.51f, 0f).Should().BeTrue();
    }

    [Fact]
    public void TheTwelveEdges_JoinCornersThatDifferOnOneAxis()
    {
        var edges = TriggerMath.Edges;

        edges.Length.Should().Be(24);
        for (var e = 0; e < edges.Length; e += 2)
            System.Numerics.BitOperations.PopCount((uint)(edges[e] ^ edges[e + 1])).Should().Be(1);
    }

    private static FrameContext Frame(Matrix4x4 viewProj)
    {
        Matrix4x4.Invert(viewProj, out var inverse);
        return new FrameContext(viewProj, inverse, Matrix4x4.Identity, Matrix4x4.Identity, Vector3.Zero, 0f, new Vector2(1920f, 1080f), Vector2.One,
            reversedZ: true, 0.1f, hasDepth: true, usedFallbackCamera: false, 1);
    }

    [Fact]
    public void AnObjectWhollyOnScreen_IsMeasuredAsItIs()
    {
        var frame = Frame(Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 1000f));
        var box = Matrix4x4.CreateScale(1f) * Matrix4x4.CreateTranslation(0f, 0f, -10f);

        GazeProbe.TryFit(in box, in frame, out _, out var scale).Should().BeFalse();
        scale.Should().Be(1f);
    }

    [Fact]
    public void AnObjectLargerThanTheScreen_IsShrunkToFit()
    {
        var viewProj = Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 1000f);
        var frame = Frame(viewProj);
        var box = Matrix4x4.CreateScale(30f, 30f, 1f) * Matrix4x4.CreateTranslation(8f, 0f, -10f);

        GazeProbe.TryFit(in box, in frame, out var fit, out var scale).Should().BeTrue();

        scale.Should().BeLessThan(1f);
        for (var corner = 0; corner < 8; corner++)
        {
            var clip = Vector4.Transform(new Vector4(TriggerMath.Corner(in box, corner), 1f), viewProj * fit);
            MathF.Abs(clip.X / clip.W).Should().BeLessThanOrEqualTo(1f);
            MathF.Abs(clip.Y / clip.W).Should().BeLessThanOrEqualTo(1f);
        }
    }

    [Fact]
    public void AnObjectReachingBehindTheCamera_IsMeasuredOnScreenOnly()
    {
        var frame = Frame(Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 1000f));
        var box = Matrix4x4.CreateScale(1f, 1f, 40f) * Matrix4x4.CreateTranslation(0f, 0f, -5f);

        GazeProbe.TryFit(in box, in frame, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Triggers_StartOutside_AndAnyVisiblePixelIsTheDefaultGaze()
    {
        new GazeOptions().VisibleFraction.Should().Be(0f);
        new GazeOptions().Measure.Should().Be(GazeMeasure.WholeObject);
        new TriggerVolumeOptions().FitToBounds.Should().BeTrue();
        new TriggerVolumeOptions().Body.Should().Be(TriggerBody.Capsule);

        var node = new Scene3D("test").CreateNode("marker");
        node.IsInsideTrigger.Should().BeFalse();
        node.IsLookedAt.Should().BeFalse();
        node.VisibleFraction.Should().Be(0f);
    }

    [Fact]
    public void ANodeWithoutMeshes_TakesItsBoxFromTheOptions()
    {
        var node = new Scene3D("test").CreateNode("zone").At(new Vector3(5f, 0f, 5f));
        node.TriggerVolume = new TriggerVolumeOptions { Size = new Vector3(4f, 2f, 6f), Center = new Vector3(0f, 1f, 0f) };

        Matrix4x4 box;
        lock (Scene3D.GraphLock)
            node.TryGetTriggerBox(out box).Should().BeTrue();

        ShouldBeClose(box.Translation, new Vector3(5f, 1f, 5f));
        TriggerMath.BodyInsideBox(in box, new Vector3(6.5f, 0f, 7.5f), 1.51f, 0f).Should().BeTrue();
        TriggerMath.BodyInsideBox(in box, new Vector3(7.5f, 0f, 5f), 1.51f, 0f).Should().BeFalse();
    }
}
