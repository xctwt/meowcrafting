using CmlLib.Core.Auth;
using CmlLib.Core.Auth.Microsoft;
using CmlLib.Core.Auth.Microsoft.Sessions;
using Microsoft.Identity.Client;
using XboxAuthNet.Game.Accounts;
using XboxAuthNet.Game.Msal;
using XboxAuthNet.Game.Msal.OAuth;

namespace Meowcrafting;

internal static class AccountLogin
{
    public static async Task<MSession> MicrosoftAsync(string id,string dir,CancellationToken token)
    {
        var app = MsalClientHelper.BuildApplication(id);
        var settings = new MsalCacheSettings
        {
            CacheDir = dir, CacheFileName = "msal.bin",
            KeyChainServiceName = "Meowcrafting", KeyChainAccountName = "launcher",
            LinuxKeyRingSchema = "club.meowcrafting.launcher",
            LinuxKeyRingLabel = "Meowcrafting", LinuxKeyRingAttr2 = new("ProductGroup","Meowcrafting")
        };
        try { await MsalClientHelper.RegisterCache(app,settings); }
        catch(Exception e) when (e is Microsoft.Identity.Client.Extensions.Msal.MsalCachePersistenceException
            or DllNotFoundException or PlatformNotSupportedException) { app=MsalClientHelper.BuildApplication(id); }
        var user = (await app.GetAccountsAsync()).FirstOrDefault();
        AuthenticationResult? login = null;
        if(user != null)
        {
            try { login = await app.AcquireTokenSilent(MsalClientHelper.XboxScopes,user).ExecuteAsync(token); }
            catch (MsalUiRequiredException) { }
        }
        login ??= await app.AcquireTokenInteractive(MsalClientHelper.XboxScopes)
            .WithUseEmbeddedWebView(false).ExecuteAsync(token);
        var handler = new JELoginHandlerBuilder()
            .WithAccountManager(new InMemoryXboxGameAccountManager(JEGameAccount.FromSessionStorage)).Build();
        var auth = handler.CreateAuthenticatorWithNewAccount(token);
        auth.AddMsalOAuth(app, msal => msal.FromResult(login));
        auth.AddXboxAuthForJE(xbox => xbox.Basic());
        auth.AddJEAuthenticator();
        return await auth.ExecuteForLauncherAsync();
    }
}
