using System.Globalization;
using RunGame.Utils;
using Xunit;

namespace RunGame.Tests
{
    /// <summary>
    /// Tests for reading typed values out of schema nodes, which Steam often stores as strings.
    /// </summary>
    public class KeyValueConversionTests
    {
        private static KeyValue Node(KeyValueType type, object value)
            => new() { Valid = true, Type = type, Value = value };

        [Theory]
        [InlineData("1", false, true)]
        [InlineData("0", true, false)]
        [InlineData("true", false, true)]
        [InlineData("False", true, false)]
        [InlineData("", true, true)]
        [InlineData("maybe", false, false)]
        public void AsBoolean_ReadsStringNodes(string text, bool defaultValue, bool expected)
        {
            Assert.Equal(expected, Node(KeyValueType.String, text).AsBoolean(defaultValue));
            Assert.Equal(expected, Node(KeyValueType.WideString, text).AsBoolean(defaultValue));
        }

        [Fact]
        public void AsBoolean_TreatsNonZeroNumbersAsTrue()
        {
            Assert.True(Node(KeyValueType.Int32, 1).AsBoolean(false));
            Assert.True(Node(KeyValueType.Float32, 1f).AsBoolean(false));
            Assert.True(Node(KeyValueType.UInt64, 1ul).AsBoolean(false));
            Assert.False(Node(KeyValueType.Float32, 0f).AsBoolean(true));
            Assert.False(Node(KeyValueType.UInt64, 0ul).AsBoolean(true));
        }

        [Fact]
        public void Numbers_AreParsedIndependentlyOfTheWindowsLocale()
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                // '.' groups thousands in German, so "0.5" used to be read as 5.
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                Assert.Equal(0.5f, Node(KeyValueType.String, "0.5").AsFloat(-1f));

                // A locale with its own minus sign.
                var customMinus = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                customMinus.NumberFormat.NegativeSign = "~";
                CultureInfo.CurrentCulture = customMinus;
                Assert.Equal(-5, Node(KeyValueType.String, "-5").AsInteger(0));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }
    }
}
