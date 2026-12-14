// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 视频 ID 工具箱.
/// </summary>
public static class IdToolkit
{
    private const long XOR_CODE = 23442827791579L;
    private const long MASK_CODE = 2251799813685247L;
    private const long MAX_AID = 1L << 51;
    private const long BASE = 58L;

    private const string DATA = "FcwAPNKTMug3GV5Lj7EJnHpWsx4tb8haYeviqBz6rkCy12mUSDQX9RdoZf";

    /// <summary>
    /// 将 AV 号转换为 BV 号.
    /// </summary>
    /// <param name="aid">AID.</param>
    /// <returns>BVId.</returns>
    public static string Av2Bv(long aid)
    {
        // 栈上缓冲 + 直接写字符：旧实现每次 new char[13] 再 new string，多一次数组分配.
        Span<char> bytes = stackalloc char[13];
        bytes[0] = 'B';
        bytes[1] = 'V';
        bytes[2] = '1';
        bytes[3..].Fill('0');
        var bvIndex = bytes.Length - 1;
        var tmp = (MAX_AID | aid) ^ XOR_CODE;

        while (tmp > 0)
        {
            bytes[bvIndex] = DATA[(int)(tmp % BASE)];
            tmp /= BASE;
            bvIndex--;
        }

        (bytes[3], bytes[9]) = (bytes[9], bytes[3]);
        (bytes[4], bytes[7]) = (bytes[7], bytes[4]);

        return new string(bytes);
    }

    /// <summary>
    /// 将 BV 号转换为 AV 号.
    /// </summary>
    /// <param name="bvid">BV Id.</param>
    /// <returns>AVId.</returns>
    public static long Bv2Av(string bvid)
    {
        // 旧实现：string.ToArray → LINQ Skip(3).ToArray → Aggregate + string.IndexOf（每字符线性找表）.
        // 一次 Bv2Av 分配 2 个 char[] + 若干枚举器；这里栈上拷贝后原位换位，逐字符在
        // base58 表 span 上查下标，零分配.
        // 正常 BV 号固定 12 位；搜框输入可能带很长的 "BV..."，超过 64 字符退回堆分配，避免 stackalloc 炸栈.
        Span<char> bvidArr = bvid.Length <= 64 ? stackalloc char[bvid.Length] : new char[bvid.Length];
        bvid.AsSpan().CopyTo(bvidArr);
        (bvidArr[3], bvidArr[9]) = (bvidArr[9], bvidArr[3]);
        (bvidArr[4], bvidArr[7]) = (bvidArr[7], bvidArr[4]);

        var tmp = 0L;
        for (var i = 3; i < bvidArr.Length; i++)
        {
            tmp = (tmp * BASE) + DATA.AsSpan().IndexOf(bvidArr[i]);
        }

        return (tmp & MASK_CODE) ^ XOR_CODE;
    }
}
