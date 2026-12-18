using FluentAssertions;
using NoireLib.Draw3D.Core;
using System;
using System.Buffers.Binary;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Verifies the vertex-shader constants and depth state used for game shadow injection.</summary>
public unsafe class Draw3DShadowCameraLayoutTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Read_CompetingMaterialBuffer_SelectsCameraRegister(int cameraSlot, int materialSlot)
    {
        Read(Shader(cameraSlot, materialSlot)).Should().Be(new ShadowCameraLayout((uint)cameraSlot, 0, 288));
    }

    [Theory]
    [InlineData("bg", 0)]
    [InlineData("character", 1)]
    public void Read_InstalledArchiveVertexShader_UsesNativeCameraStruct(string package, uint slot)
    {
        var game = GameDataFixture.TryOpen();
        if (game == null)
            Assert.Skip("No game installation found.");

        var shaderPackage = game.GetFile($"shader/sm5/shpk/{package}.shpk");
        shaderPackage.Should().NotBeNull();
        var bytecode = FirstVertexShader(shaderPackage!.Data);
        bytecode.IsEmpty.Should().BeFalse("the shader package contains a vertex shader");

        ShadowCameraLayout.Read(bytecode, out var hasBinding).Should().Be(new ShadowCameraLayout(slot, 0, 288));
        hasBinding.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, 1, 0, 0, 288)]
    [InlineData(1, 0, 2, 32, 320)]
    public void Read_NestedCameraStruct_AddsParentOffset(int cameraSlot, int materialSlot, int parentRegister, int viewOffset, int clipOffset)
    {
        var shader = StructShader(cameraSlot, materialSlot, parentRegister);
        Read(shader).Should().Be(new ShadowCameraLayout((uint)cameraSlot, viewOffset, clipOffset));
    }

    [Theory]
    [InlineData("column_major", "float4x4", "g_CameraParameter")]
    [InlineData("row_major", "float3x4", "g_CameraParameter")]
    [InlineData("row_major", "float4x4", "OtherCamera")]
    public void Read_NestedIncompatibleLayout_RejectsEvenWithCameraRegister(string major, string clipType, string parent)
    {
        var shader = StructShader(1, 0, 0, major, clipType, parent);
        Read(shader, out var hasBinding).Should().BeNull();
        hasBinding.Should().BeTrue();
    }

    [Fact]
    public void Read_AlignedVariablesMoved_UsesReflectedOffsets()
    {
        Read(Shader(1, 0, viewRegister: 2, clipRegister: 20)).Should().Be(new ShadowCameraLayout(1, 32, 320));
    }

    [Fact]
    public void Read_ProjectionIsColumnMajor_RejectsRowCopy()
    {
        Read(Shader(1, 0, major: "column_major")).Should().BeNull();
    }

    [Fact]
    public void Read_MatricesDoNotBelongToNativeCamera_RejectsSizeLookalike()
    {
        Read(Shader(1, 0, cameraName: "Unrelated")).Should().BeNull();
    }

    [Fact]
    public void Read_TextureWithCameraName_IsNotAnAbsentCameraBinding()
    {
        const string source = """
            Texture2D<float4> g_CameraParameter : register(t0);
            float4 main(float4 position : POSITION) : SV_Position
            {
                return position + g_CameraParameter.Load(int3(0, 0, 0));
            }
            """;

        Read(source, out var hasBinding).Should().BeNull();
        hasBinding.Should().BeTrue();
    }

    [Theory]
    [InlineData(352, true)]
    [InlineData(1024, true)]
    [InlineData(336, false)]
    [InlineData(64, false)]
    public void Fits_BoundBufferMustCoverBothMatrixWindows(uint size, bool fits)
    {
        new ShadowCameraLayout(1, 0, 288).Fits(size).Should().Be(fits);
    }

    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    public void WritesDepth_BoundDepthViewAndState_OnlyAcceptsWritablePair(bool hasView, bool enabled, bool writeMask, bool expected)
    {
        ShadowCameraLayout.WritesDepth(hasView, enabled, writeMask).Should().Be(expected);
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(48, false)]
    [InlineData(512, false)]
    [InlineData(1024, false)]
    public void IsLegacyDirect_OnlyExactSingleMatrixRetainsFallback(uint bytes, bool expected)
    {
        ShadowCameraLayout.IsLegacyDirect(bytes).Should().Be(expected);
    }

    private static ReadOnlySpan<byte> FirstVertexShader(ReadOnlySpan<byte> package)
    {
        while (package.Length >= 32)
        {
            var offset = package.IndexOf("DXBC"u8);
            if (offset < 0 || package.Length - offset < 32)
                break;

            package = package[offset..];

            var size = BinaryPrimitives.ReadInt32LittleEndian(package[24..]);
            var chunks = BinaryPrimitives.ReadInt32LittleEndian(package[28..]);
            if (size < 32 || size > package.Length || chunks < 0 || chunks > (size - 32) / 4)
            {
                package = package[4..];
                continue;
            }

            var blob = package[..size];
            for (var i = 0; i < chunks; i++)
            {
                var chunkOffset = BinaryPrimitives.ReadInt32LittleEndian(blob[(32 + i * 4)..]);
                if (chunkOffset < 0 || chunkOffset > size - 12)
                    continue;

                var chunk = blob[chunkOffset..];
                if ((chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
                    && (BinaryPrimitives.ReadUInt32LittleEndian(chunk[8..]) >> 16) == 1)
                    return blob;
            }

            package = package[size..];
        }

        return default;
    }

    private static ShadowCameraLayout? Read(string source) => Read(source, out _);

    private static ShadowCameraLayout? Read(string source, out bool hasBinding)
    {
        ShaderCompiler.TryCompile("shadow-layout-test", source, "main", "vs_5_0", null, out var bytecode, out var error)
            .Should().BeTrue(error);
        using (bytecode)
        {
            var blob = bytecode.Get();
            return ShadowCameraLayout.Read(new ReadOnlySpan<byte>(blob->GetBufferPointer(), (int)blob->GetBufferSize()), out hasBinding);
        }
    }

    private static string StructShader(int cameraSlot, int materialSlot, int parentRegister,
        string major = "row_major", string clipType = "float4x4", string parent = "g_CameraParameter")
        => $$"""
            struct CameraParameter
            {
                row_major float3x4 m_ViewMatrix;
                float4 unusedRows[15];
                {{major}} {{clipType}} m_ProjectionMatrix;
            };
            cbuffer g_MaterialParameter : register(b{{materialSlot}})
            {
                float4 g_Material[32];
            };
            cbuffer g_CameraParameter : register(b{{cameraSlot}})
            {
                CameraParameter {{parent}} : packoffset(c{{parentRegister}});
            };
            float4 main(float4 position : POSITION) : SV_Position
            {
                float3 view = mul({{parent}}.m_ViewMatrix, position);
                return float4(view, 1) + {{parent}}.m_ProjectionMatrix[0] + g_Material[31];
            }
            """;

    private static string Shader(int cameraSlot, int materialSlot, int viewRegister = 0, int clipRegister = 18, string major = "row_major", string cameraName = "g_CameraParameter")
        => $$"""
            cbuffer g_MaterialParameter : register(b{{materialSlot}})
            {
                float4 g_Material[32];
            };
            cbuffer {{cameraName}} : register(b{{cameraSlot}})
            {
                row_major float3x4 m_ViewMatrix : packoffset(c{{viewRegister}});
                {{major}} float4x4 m_ProjectionMatrix : packoffset(c{{clipRegister}});
            };
            float4 main(float4 position : POSITION) : SV_Position
            {
                float3 view = mul(m_ViewMatrix, position);
                return mul(m_ProjectionMatrix, float4(view, 1)) + g_Material[31];
            }
            """;
}
