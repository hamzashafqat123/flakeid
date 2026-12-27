using System.Text.Json;
using FlakeId.Core;

namespace FlakeId.Tests;

public class TextFormTests
{
    [Theory]
    [InlineData(0, "00000000000")]
    [InlineData(61, "0000000000z")]
    [InlineData(62, "00000000010")]
    [InlineData(long.MaxValue, "AzL8n0Y58m7")]
    public void Base62_of_known_values(long id, string text)
    {
        Assert.Equal(text, Base62.Encode(id));
        Assert.True(Base62.TryDecode(text, out var back));
        Assert.Equal(id, back);
    }

    [Fact]
    public void Base62_sorts_like_the_number()
    {
        var random = new Random(11);
        for (var i = 0; i < 20_000; i++)
        {
            var a = random.NextInt64();
            var b = i % 2 == 0 ? random.NextInt64() : Math.Max(0, a + random.Next(-100, 100));

            Assert.Equal(
                Math.Sign(a.CompareTo(b)),
                Math.Sign(string.CompareOrdinal(Base62.Encode(a), Base62.Encode(b))));
            Assert.True(Base62.TryDecode(Base62.Encode(a), out var back));
            Assert.Equal(a, back);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0000000001")] // too short
    [InlineData("000000000001")] // too long
    [InlineData("0000000000-")]
    [InlineData("0000000000é")]
    [InlineData("AzL8n0Y58m8")] // one more than fits
    [InlineData("zzzzzzzzzzz")] // would wrap around
    public void Base62_rejects_everything_else(string? text) => Assert.False(Base62.TryDecode(text, out _));

    [Fact]
    public void Json_uses_strings_and_refuses_numbers()
    {
        var options = new JsonSerializerOptions { Converters = { new FlakeJsonConverter() } };

        Assert.Equal("\"9007199254740993\"", JsonSerializer.Serialize(9007199254740993, options));
        Assert.Equal(9007199254740993, JsonSerializer.Deserialize<long>("\"9007199254740993\"", options));
        foreach (var bad in new[] { "9007199254740993", "\"-1\"", "\"\"", "\" 1\"", "\"9223372036854775808\"", "null" })
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<long>(bad, options));
        }
    }
}
