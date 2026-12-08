using EvaPulse.Core.Collections;

namespace EvaPulse.Core.Tests.Collections;

public class RingBufferTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_RejectsNonPositiveCapacity(int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RingBuffer<int>(capacity));
    }

    [Fact]
    public void Add_BelowCapacity_KeepsInsertionOrder()
    {
        var buffer = new RingBuffer<int>(5);
        buffer.Add(1);
        buffer.Add(2);
        buffer.Add(3);

        Assert.Equal(3, buffer.Count);
        Assert.False(buffer.IsFull);
        Assert.Equal(new[] { 1, 2, 3 }, buffer.ToArray());
        Assert.Equal(1, buffer.Oldest);
        Assert.Equal(3, buffer.Newest);
        Assert.Equal(0, buffer.OverwrittenCount);
    }

    [Fact]
    public void Add_WhenFull_OverwritesOldestFirst()
    {
        var buffer = new RingBuffer<int>(3);
        Assert.False(buffer.Add(1));
        Assert.False(buffer.Add(2));
        Assert.False(buffer.Add(3));
        Assert.True(buffer.Add(4));
        Assert.True(buffer.Add(5));

        Assert.Equal(3, buffer.Count);
        Assert.True(buffer.IsFull);
        Assert.Equal(new[] { 3, 4, 5 }, buffer.ToArray());
        Assert.Equal(3, buffer[0]);
        Assert.Equal(5, buffer[2]);
        Assert.Equal(2, buffer.OverwrittenCount);
    }

    [Fact]
    public void Indexer_OutOfRange_Throws()
    {
        var buffer = new RingBuffer<int>(3);
        buffer.Add(1);

        Assert.Throws<ArgumentOutOfRangeException>(() => buffer[1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer[-1]);
    }

    [Fact]
    public void Newest_And_Oldest_OnEmptyBuffer_Throw()
    {
        var buffer = new RingBuffer<int>(3);

        Assert.Throws<InvalidOperationException>(() => buffer.Newest);
        Assert.Throws<InvalidOperationException>(() => buffer.Oldest);
    }

    [Fact]
    public void Clear_ResetsContentAndCounters()
    {
        var buffer = new RingBuffer<int>(2);
        buffer.Add(1);
        buffer.Add(2);
        buffer.Add(3);

        buffer.Clear();

        Assert.Equal(0, buffer.Count);
        Assert.Equal(0, buffer.OverwrittenCount);
        Assert.Empty(buffer.ToArray());

        buffer.Add(9);
        Assert.Equal(9, buffer.Oldest);
    }

    [Fact]
    public void BoundedStorage_MillionsOfAdds_NeverExceedCapacity()
    {
        const int capacity = 100;
        var buffer = new RingBuffer<long>(capacity);

        for (long i = 1; i <= 1_000_000; i++)
        {
            buffer.Add(i);
        }

        Assert.Equal(capacity, buffer.Count);
        Assert.Equal(capacity, buffer.Capacity);
        Assert.Equal(999_901, buffer.Oldest);
        Assert.Equal(1_000_000, buffer.Newest);
        Assert.Equal(1_000_000 - capacity, buffer.OverwrittenCount);
    }
}
