namespace VMNotify;

public sealed record TrayImage(int Width, int Height, string ArgbHex)
{
    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");
    public void Validate()
    {
        if (Width is < 1 or > 32 || Height is < 1 or > 32 || ArgbHex == null || ArgbHex.Length != Width * Height * 8 || ArgbHex.AsSpan().ContainsAnyExcept(HexDigits))
            throw new InvalidDataException("无效的托盘图像数据。");
    }
    public byte[] BgraPixels()
    {
        Validate();
        var argb = Convert.FromHexString(ArgbHex);
        for (int i = 0; i < argb.Length; i += 4) argb.AsSpan(i, 4).Reverse();
        return argb;
    }
}
