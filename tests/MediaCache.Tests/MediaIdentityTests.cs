// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Media;

namespace MediaCache.Tests;

/// <summary>
/// 两级身份（P1）：内容身份决定缓存 key，必须对 host / 签名不敏感；
/// 地址身份记 host / 路径 / 签名到期时间，决定何时续期、能不能换节点。
/// <para>
/// 守的是「换 CDN 就丢缓存」这个前置阻塞：只要换了节点但内容身份不变，
/// 缓存条目就还能命中；而换地址必须限定在同一路径（同一份字节）上，不能拿别的内容来拼。
/// </para>
/// </summary>
internal static class MediaIdentityTests
{
    private const string EntityPath = "/upgcxcode/1/2/3.m4s";

    public static void Register()
    {
        TestHost.Add("身份：同一路径换 host 与签名，内容身份与哈希都不变", () =>
        {
            var a = MediaStreamIdentity.Create(
                "BV1xx", "1001", "80", "7", "video/mp4", 3000000, null, null,
                "https://upos-sz-mirrorcos.bilivideo.com" + EntityPath + "?deadline=111&upsig=aaa");
            var b = MediaStreamIdentity.Create(
                "BV1xx", "1001", "80", "7", "video/mp4", 3000000, null, null,
                "https://upos-sz-mirrorhwo1.bilivideo.com" + EntityPath + "?deadline=999&upsig=bbb&os=cos");

            Assert.True(a.Equals(b), "换节点/换签名不该变成另一个内容");
            Assert.Equal(a.GetHashCode(), b.GetHashCode(), "哈希也必须一致，否则字典 key 对不上");
            Assert.Equal(EntityPath, a.Fingerprint, "指纹就是路径");
        });

        TestHost.Add("身份：不同路径（不同资源）内容身份必须不同", () =>
        {
            var a = MediaStreamIdentity.Create("BV1xx", "1001", "80", "7", "video/mp4", 3000000, null, null, "https://h/upgcxcode/1/2/3.m4s?deadline=1");
            var b = MediaStreamIdentity.Create("BV1xx", "1001", "80", "7", "video/mp4", 3000000, null, null, "https://h/upgcxcode/4/5/6.m4s?deadline=1");
            Assert.False(a.Equals(b), "路径不同就是另一份媒体");
        });

        TestHost.Add("地址身份：读出签名剩余寿命，并判是否临近过期", () =>
        {
            var now = DateTimeOffset.FromUnixTimeSeconds(1_000_000);
            var address = new MediaUpstreamAddress("https://upos-sz-mirrorcos.bilivideo.com" + EntityPath + "?deadline=1000045&upsig=x");

            Assert.Equal(TimeSpan.FromSeconds(45), address.RemainingLifetimeAt(now), "剩 45 秒");
            Assert.True(address.IsNearExpiry(TimeSpan.FromSeconds(60), now), "剩 45 秒应判临近过期（阈值 60 秒）");
            Assert.False(address.IsNearExpiry(TimeSpan.FromSeconds(30), now), "剩 45 秒不该在 30 秒阈值下判过期");
        });

        TestHost.Add("地址身份：不带 deadline 的地址不凭空判过期", () =>
        {
            var address = new MediaUpstreamAddress("https://upos-sz-mirrorcos.bilivideo.com" + EntityPath);
            Assert.True(address.RemainingLifetime is null, "没有 deadline 就没有剩余寿命");
            Assert.False(address.IsNearExpiry(TimeSpan.FromMinutes(10)), "没有到期证据不能判它过期");
        });

        TestHost.Add("地址身份：只接受同路径换地址，跨实体一律拒绝", () =>
        {
            var address = new MediaUpstreamAddress("https://upos-sz-mirrorcos.bilivideo.com" + EntityPath + "?deadline=111&upsig=aaa");

            var sameEntity = new MediaUpstreamAddress("https://upos-sz-mirrorhwo1.bilivideo.com" + EntityPath + "?deadline=222&upsig=bbb");
            Assert.True(address.IsSameEntityAs(sameEntity), "同路径应判同一实体");

            var otherEntity = new MediaUpstreamAddress("https://upos-sz-mirrorhwo1.bilivideo.com/upgcxcode/9/9/9.m4s?deadline=222&upsig=bbb");
            Assert.False(address.IsSameEntityAs(otherEntity), "不同路径不是同一实体");

            Assert.False(address.TryReplace(otherEntity.Url), "跨路径换地址必须被拒绝（拼字节会毁缓存）");
            Assert.Equal(0L, address.Generation, "被拒绝的轮换不该抬代次");

            Assert.True(address.TryReplace(sameEntity.Url), "同路径换节点应接受");
            Assert.Equal(1L, address.Generation, "接受后轮换代次 +1");
            Assert.Equal("upos-sz-mirrorhwo1.bilivideo.com", address.Host, "host 跟着换");
            Assert.Equal(EntityPath, address.Path, "路径不变");
        });

        TestHost.Add("地址身份：换地址不改媒体描述符的内容身份，缓存 key 不变", () =>
        {
            var identity = MediaStreamIdentity.Create("BV1xx", "1001", "80", "7", "video/mp4", 3000000, null, null, "https://a" + EntityPath + "?deadline=1");
            var descriptor = new MediaStreamSourceDescriptor("https://a" + EntityPath + "?deadline=1&upsig=a", identity);

            Assert.True(descriptor.Address.TryReplace("https://b" + EntityPath + "?deadline=2&upsig=b"), "同路径换节点应成功");
            Assert.Equal("https://b" + EntityPath + "?deadline=2&upsig=b", descriptor.Url, "描述符的当前地址跟着变");
            Assert.True(descriptor.Identity.Equals(identity), "内容身份不因换地址而变化（缓存还能命中）");
        });
    }
}
