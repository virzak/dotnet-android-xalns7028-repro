#if ANDROID
using Android.App;
using Android.OS;

namespace MyApp;

[Activity(Label = "Repro", MainLauncher = true)]
public class MainActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        System.Console.WriteLine(new MyLib.Greeter().Hello());
    }
}
#endif
