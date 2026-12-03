using System.Runtime.InteropServices;

namespace WUDriverKit.WindowsUpdate;

// BeginDownload insists on callback objects. Progress is read by polling the job, so these do nothing;
// they only have to answer QueryInterface for the two callback interfaces.

[ComVisible(true)]
[Guid("8C3F1CDD-6173-4591-AEBD-A56A53CA77C1")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDownloadProgressChangedCallback
{
    void Invoke([MarshalAs(UnmanagedType.IDispatch)] object downloadJob, [MarshalAs(UnmanagedType.IDispatch)] object callbackArgs);
}

[ComVisible(true)]
[Guid("77254866-9F5B-4C8E-B9E2-C77A8530D64B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDownloadCompletedCallback
{
    void Invoke([MarshalAs(UnmanagedType.IDispatch)] object downloadJob, [MarshalAs(UnmanagedType.IDispatch)] object callbackArgs);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class IgnoredDownloadCallback : IDownloadProgressChangedCallback, IDownloadCompletedCallback
{
    void IDownloadProgressChangedCallback.Invoke(object downloadJob, object callbackArgs) { }

    void IDownloadCompletedCallback.Invoke(object downloadJob, object callbackArgs) { }
}
