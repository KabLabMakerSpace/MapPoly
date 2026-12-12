namespace MapPoly;

public partial class App : Application
{
	readonly MainPage _mainPage;

	public App(MainPage mainPage)
	{
		InitializeComponent();
		_mainPage = mainPage;
	}

	protected override Window CreateWindow(IActivationState? activationState)
		=> new(new NavigationPage(_mainPage)
		{
			BarBackgroundColor = Color.FromArgb("#0B3D5C"),
			BarTextColor = Colors.White,
		})
		{ Title = "MapPoly" };
}
