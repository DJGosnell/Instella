using Instella.Core.BSDiff;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests;

public class BSDiffTests
{
    [Test]
    public async Task CreateAndApplyPatch_IdenticalFiles_ProducesValidPatch()
    {
        var oldData = "Hello, World!"u8.ToArray();
        var newData = "Hello, World!"u8.ToArray();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Apply_HeaderAnnouncingMoreThanTheCap_IsRefusedBeforeAnyWork()
    {
        // The patch is unsigned; its header's newSize must not exceed the signed file size.
        var oldData = "Hello, World!"u8.ToArray();
        var newData = new byte[4096];
        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);
        var patch = patchStream.ToArray();
        using var output = new MemoryStream();

        var ex = Assert.ThrowsExactly<InvalidDataException>(() => BSPatch.Apply(new MemoryStream(oldData),
            (offset, length) => new MemoryStream(patch, (int)offset, length > 0 ? (int)length : patch.Length - (int)offset),
            output, maxOutputSize: 100));

        await Assert.That(ex!.Message).Contains("4096");
        await Assert.That(output.Length).IsZero();
    }

    [Test]
    public async Task CreateAndApplyPatch_SmallChange_ProducesValidPatch()
    {
        var oldData = "Hello, World!"u8.ToArray();
        var newData = "Hello, Universe!"u8.ToArray();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CreateAndApplyPatch_CompletelyDifferentFiles_ProducesValidPatch()
    {
        var oldData = "AAAAAAAAAA"u8.ToArray();
        var newData = "BBBBBBBBBB"u8.ToArray();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CreateAndApplyPatch_AppendedData_ProducesValidPatch()
    {
        var oldData = "Hello"u8.ToArray();
        var newData = "Hello, World!"u8.ToArray();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CreateAndApplyPatch_TruncatedData_ProducesValidPatch()
    {
        var oldData = "Hello, World!"u8.ToArray();
        var newData = "Hello"u8.ToArray();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CreateAndApplyPatch_EmptyToNonEmpty_ProducesValidPatch()
    {
        var oldData = Array.Empty<byte>();
        var newData = "Hello, World!"u8.ToArray();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CreateAndApplyPatch_NonEmptyToEmpty_ProducesValidPatch()
    {
        var oldData = "Hello, World!"u8.ToArray();
        var newData = Array.Empty<byte>();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CreateAndApplyPatch_LargerBinaryData_ProducesValidPatch()
    {
        // Create some pseudo-binary data
        var random = new Random(42); // Fixed seed for reproducibility
        var oldData = new byte[4096];
        random.NextBytes(oldData);

        // Modify ~10% of the data
        var newData = (byte[])oldData.Clone();
        for (int i = 0; i < 400; i++)
        {
            newData[random.Next(newData.Length)] = (byte)random.Next(256);
        }

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CreateAndApplyPatch_RepetitiveData_ProducesValidPatch()
    {
        // Repetitive data should compress well
        var oldData = new byte[1000];
        for (int i = 0; i < oldData.Length; i++)
            oldData[i] = (byte)(i % 10);

        var newData = new byte[1000];
        for (int i = 0; i < newData.Length; i++)
            newData[i] = (byte)((i + 1) % 10);

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        patchStream.Position = 0;
        using var outputStream = new MemoryStream();
        BSPatch.Apply(oldData, patchStream.ToArray(), outputStream);

        await Assert.That(outputStream.ToArray()).IsEquivalentTo(newData, CollectionOrdering.Matching);
    }

    [Test]
    public void Create_NullOutputStream_ThrowsArgumentNullException()
    {
        var oldData = "test"u8.ToArray();
        var newData = "test"u8.ToArray();

        Assert.ThrowsExactly<ArgumentNullException>(() => BSDiffEncoder.Create(oldData, newData, null!));
    }

    [Test]
    public void Create_NonSeekableStream_ThrowsArgumentException()
    {
        var oldData = "test"u8.ToArray();
        var newData = "test"u8.ToArray();

        using var stream = new NonSeekableStream();
        Assert.ThrowsExactly<ArgumentException>(() => BSDiffEncoder.Create(oldData, newData, stream));
    }

    [Test]
    public void Apply_NegativeNewSize_ThrowsInvalidOperation()
    {
        var oldData = "Hello"u8.ToArray();
        var newData = "World"u8.ToArray();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        // Byte 31 is the high byte of the offtin-encoded newSize; its top bit is the sign.
        var patchBytes = patchStream.ToArray();
        patchBytes[31] = 0x80;

        using var outputStream = new MemoryStream();
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            BSPatch.Apply(oldData, patchBytes, outputStream));
    }

    [Test]
    public async Task Apply_Byte31IsHighByteOfNewSize_NotAVersionByte()
    {
        var oldData = "Hello"u8.ToArray();
        var newData = "World"u8.ToArray();

        using var patchStream = new MemoryStream();
        BSDiffEncoder.Create(oldData, newData, patchStream);

        // BSDIFF40 has no version byte: offset 31 is the high byte of newSize. Setting
        // it to 0x01 must NOT be accepted as a "version"; it makes newSize ~2^56, which
        // the patch cannot satisfy, so application fails instead of succeeding.
        var patchBytes = patchStream.ToArray();
        await Assert.That(patchBytes[31]).IsEqualTo(0x00);
        patchBytes[31] = 0x01;

        using var outputStream = new MemoryStream();
        var thrown = Assert.Throws<Exception>(() => BSPatch.Apply(oldData, patchBytes, outputStream));
        await Assert.That(thrown is InvalidOperationException or EndOfStreamException).IsTrue().Because($"threw {thrown.GetType()}");
    }

    [Test]
    public void WritePackedLong_SpanTooSmall_ThrowsArgumentException()
    {
        var small = new byte[7];
        Assert.ThrowsExactly<ArgumentException>(() => SpanExtensions.WritePackedLong(small.AsSpan(), 42));
    }

    [Test]
    public async Task WritePackedLong_ExactlyEightBytes_Succeeds()
    {
        var exact = new byte[8];
        SpanExtensions.WritePackedLong(exact.AsSpan(), 42);
        await Assert.That(SpanExtensions.ReadPackedLong((ReadOnlySpan<byte>)exact)).IsEqualTo(42);
    }

    private class NonSeekableStream : MemoryStream
    {
        public override bool CanSeek => false;
    }
}
