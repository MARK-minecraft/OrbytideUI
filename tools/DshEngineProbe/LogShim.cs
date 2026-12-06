namespace NativeAssistantPrototype;

/// <summary>
/// 产品里 <see cref="PrototypeLog"/> 落在 App.xaml.cs（那是 WPF 的文件，探针不编它）。
/// 探针要的是同一份 DshEngine.cs，所以这里给一个只写控制台的替身——日志内容不参与断言，
/// 但少了它，探针就编不过，也就测不到真正要测的东西。
/// </summary>
internal static class PrototypeLog
{
    public static void Write(string message) => Console.WriteLine($"       · {message}");
}
