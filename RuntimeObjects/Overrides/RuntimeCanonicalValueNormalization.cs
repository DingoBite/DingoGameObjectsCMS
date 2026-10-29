using System;
using System.Text;

namespace DingoGameObjectsCMS.RuntimeObjects.Overrides
{
    /// <summary>Value equivalents of the canonical writer/reader round trip used by generated owned remapping.</summary>
    public static class RuntimeCanonicalValueNormalization
    {
        private static readonly UTF8Encoding UTF8 = new(false, true);

        public static float Single(float value) => value == 0f ? 0f : float.IsNaN(value) ? BitConverter.Int32BitsToSingle(unchecked((int)0x7fc00000)) : value;
        public static double Double(double value) => value == 0d ? 0d : double.IsNaN(value) ? BitConverter.Int64BitsToDouble(unchecked((long)0x7ff8000000000000)) : value;

        public static string String(string value)
        {
            if (value != null)
                UTF8.GetByteCount(value);
            return value;
        }
    }
}
