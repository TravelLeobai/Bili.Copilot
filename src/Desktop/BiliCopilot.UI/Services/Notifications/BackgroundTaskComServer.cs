// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.ApplicationModel.Background;
using WinRT;

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 后台任务的**进程外 COM 宿主**：注册类厂、等任务跑完、撤销、退出.
/// <para>
/// 这条路径是「Windows App SDK 全信任后台任务」的标准形态：
/// 系统触发时由 <c>backgroundtaskhost</c> 里那个 <c>UniversalBGTask.Task</c> 去
/// <c>CoCreateInstance</c> 清单里声明的 CLSID，激活的就是本进程（我们自己就注册成 LocalServer），
/// 所以我们必须在 <c>Main</c> 里先把类厂挂上、然后阻塞等任务结束.
/// </para>
/// <para>
/// 用**源生成 COM**（<see cref="GeneratedComInterfaceAttribute"/> / <see cref="GeneratedComClassAttribute"/>）
/// 而不是 <c>[ComImport]</c> + <c>[MarshalAs(UnmanagedType.Interface)]</c>：内置 COM 互操作在
/// Release/裁剪发布时会报 IL2050 与 CsWinRT1033，本项目 <c>NoWarn</c> 里补 IL2050 只是把门堵上，
/// 源生成包装器是真正能裁的那种（上游同一处也是这么改的）.
/// </para>
/// </summary>
internal static partial class BackgroundTaskComServer
{
    /// <summary>
    /// 清单里 <c>com:ExeServer Arguments</c> 的值，必须逐字一致（含前导单横线）.
    /// </summary>
    public const string ServerArgument = "-RegisterForBGTaskServer";

    private const uint ClsCtxLocalServer = 0x4;
    private const uint RegClsMultipleUse = 0x1;

    /// <summary>
    /// <c>CLASS_E_NOAGGREGATION</c>：我们不支持聚合，外层传了 pUnkOuter 就直接拒.
    /// </summary>
    private const int ClassENoAggregation = unchecked((int)0x80040110);

    /// <summary>
    /// 进程存活上限：系统对后台任务本身有 ~30s 的量级要求，这里留余量；
    /// 超过就直接退出，绝不因为「任务没回来」把进程挂成常驻.
    /// </summary>
    private static readonly TimeSpan HardLifetimeCap = TimeSpan.FromSeconds(45);

    private static ManualResetEventSlim? _completedEvent;

    /// <summary>
    /// 任务跑完（或失败）后调用，让 <see cref="Run"/> 放行并退出进程.
    /// </summary>
    public static void SignalCompleted() => _completedEvent?.Set();

    /// <summary>
    /// 阻塞式运行 COM 宿主，直到任务完成或触到存活上限.
    /// </summary>
    /// <param name="taskClsid">后台任务类的 CLSID（必须与清单 <c>com:Class Id</c> 一致）.</param>
    public static void Run(Guid taskClsid)
    {
        using var completed = new ManualResetEventSlim(false);
        _completedEvent = completed;

        var wrappers = new StrategyBasedComWrappers();
        var factory = new BackgroundTaskClassFactory();
        var factoryUnknown = IntPtr.Zero;
        uint cookie = 0;

        try
        {
            factoryUnknown = wrappers.GetOrCreateComInterfaceForObject(factory, CreateComInterfaceFlags.None);
            var hr = CoRegisterClassObject(in taskClsid, factoryUnknown, ClsCtxLocalServer, RegClsMultipleUse, out cookie);
            if (hr < 0)
            {
                BgNotifyLog.Write($"com-server register-failed hr=0x{hr:X8}");
                return;
            }

            BgNotifyLog.Write("com-server registered, waiting for activation");
            _ = completed.Wait(HardLifetimeCap);
        }
        finally
        {
            _completedEvent = null;
            if (cookie != 0)
            {
                _ = CoRevokeClassObject(cookie);
            }

            if (factoryUnknown != IntPtr.Zero)
            {
                _ = Marshal.Release(factoryUnknown);
            }
        }
    }

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CoRegisterClassObject(
        in Guid rclsid,
        IntPtr pUnk,
        uint dwClsContext,
        uint flags,
        out uint lpdwRegister);

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CoRevokeClassObject(uint dwRegister);

    /// <summary>
    /// 标准 <c>IClassFactory</c>.
    /// </summary>
    [GeneratedComInterface]
    [Guid("00000001-0000-0000-C000-000000000046")]
    internal partial interface IClassFactory
    {
        /// <summary>
        /// 造一个后台任务实例.
        /// </summary>
        /// <param name="pUnkOuter">聚合外层（必须为空）.</param>
        /// <param name="riid">请求的接口.</param>
        /// <param name="ppvObject">结果指针.</param>
        /// <returns>HRESULT.</returns>
        [PreserveSig]
        int CreateInstance(IntPtr pUnkOuter, in Guid riid, out IntPtr ppvObject);

        /// <summary>
        /// 锁住服务（这里不需要，直接返回 S_OK）.
        /// </summary>
        /// <param name="fLock">true 加锁 / false 解锁.</param>
        /// <returns>HRESULT.</returns>
        [PreserveSig]
        int LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock);
    }

    /// <summary>
    /// 只认 <see cref="IBackgroundTask"/> 的类厂.
    /// </summary>
    [GeneratedComClass]
    internal sealed partial class BackgroundTaskClassFactory : IClassFactory
    {
        /// <inheritdoc/>
        public int CreateInstance(IntPtr pUnkOuter, in Guid riid, out IntPtr ppvObject)
        {
            ppvObject = IntPtr.Zero;
            if (pUnkOuter != IntPtr.Zero)
            {
                return ClassENoAggregation;
            }

            var task = new VideoMomentBackgroundTask();
            var taskPtr = MarshalInterface<IBackgroundTask>.FromManaged(task);
            if (riid == typeof(IBackgroundTask).GUID)
            {
                // 所有权交给调用方，这里不再 Release.
                ppvObject = taskPtr;
                return 0;
            }

            // UniversalBGTask 要的是 IID_IBackgroundTask；其它接口一律走 QueryInterface 判，别硬写死 E_NOINTERFACE.
            var hr = Marshal.QueryInterface(taskPtr, in riid, out ppvObject);
            _ = Marshal.Release(taskPtr);
            return hr;
        }

        /// <inheritdoc/>
        public int LockServer(bool fLock) => 0;
    }
}