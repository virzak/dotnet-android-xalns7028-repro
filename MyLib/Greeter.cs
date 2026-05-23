namespace MyLib;

public class Greeter
{
    public string Hello() =>
#if ANDROID
        "Hello from Android";
#else
        "Hello from Desktop";
#endif
}
