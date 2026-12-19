using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private sealed class UsageCounter : IGroupUsageProviders
        {
            internal int Calls;
            internal readonly ManualResetEventSlim Gate = new ManualResetEventSlim(false);
            public UsageContext Context(string id) { return new UsageContext(15,UsageBrowser.Daily); }
            public UsageReading Read(UsageProvider provider, UsageContext context)
            {
                Interlocked.Increment(ref Calls);
                if (provider == UsageProvider.Codex) Gate.Wait(2000);
                if (provider == UsageProvider.DeepSeek) throw new IOException("not-displayable");
                return new UsageReading("54%",context.Browser.ToString());
            }
        }

        private static int RunGroupUsage()
        {
            var data=Path.Combine(Root,"usage-"+Guid.NewGuid().ToString("N"),"data");
            Directory.CreateDirectory(data);
            var store=new WorkStore(data);
            var original=ModelSettings.Read(data);
            Assert(original.UsageMinutes==15,"previous settings must default to 15 minutes");
            ModelSettings.Update(data,s=>s.GroupUsageRefreshMinutes=0);
            Assert(ModelSettings.Read(data).UsageMinutes==0,"manual refresh must round trip");
            ModelSettings.Update(data,s=>s.GroupUsageRefreshMinutes=30);
            var settings=ModelSettings.Read(data);
            Assert(settings.UsageMinutes==30 && settings.Gemini==original.Gemini,"settings changed other models");

            var codex=GroupUsageFormats.Codex(new {primary=new {usedPercent=46,windowDurationMins=10080}}.ToMapForUsage());
            Assert(codex.Value=="54%" && codex.Detail.Contains("7 天") && !codex.Detail.Contains("5 小时"),"weekly only");
            var dual=GroupUsageFormats.Codex(new {primary=new {usedPercent=5,windowDurationMins=10080},
                secondary=new {usedPercent=45,windowDurationMins=300}}.ToMapForUsage());
            Assert(dual.Value=="55%" && dual.Detail.Contains("5 小时") && dual.Detail.Contains("7 天"),"limiting window");
            Assert(GroupUsageFormats.Codex(new {primary=new {usedPercent=0}}.ToMapForUsage()).Value=="100%","true zero usage");
            Assert(GroupUsageFormats.Codex(null).Value=="—" &&
                GroupUsageFormats.Codex(new {primary=new {usedPercent=101}}.ToMapForUsage()).Value=="—","invalid quota");
            var gemini=GroupUsageFormats.Gemini(new {status="ok",used=0,weekly=13}.ToMapForUsage(),UsageBrowser.Daily);
            Assert(gemini.Value=="100%" && gemini.Detail.Contains("每周已用 13%"),"Gemini current window");
            Assert(GroupUsageFormats.Gemini(new {status="ok",weekly=13}.ToMapForUsage(),UsageBrowser.Daily).Value=="—","weekly cannot replace 5h");
            var login=GroupUsageFormats.Gemini(new {status="redirect"}.ToMapForUsage(),UsageBrowser.Dedicated);
            Assert(login.Detail.Contains("专用 Chrome") && login.RefreshAt(15)==DateTime.MaxValue,"no repeated login tabs");
            var busy=GroupUsageFormats.Gemini(new {status="busy"}.ToMapForUsage(),UsageBrowser.Daily);
            Assert(busy.RefreshAt(15)==busy.CheckedUtc+GroupUsagePolicy.BusyRefresh &&
                busy.RefreshAt(0)==DateTime.MaxValue,"brief busy response must not poison a full refresh interval");
            var deep=GroupUsageFormats.DeepSeek(new {is_available=true,balance_infos=new[] {
                new {currency="CNY",total_balance="32.96",topped_up_balance="31.96",granted_balance="1.00"}}}.ToMapForUsage(),"工作台设置");
            Assert(deep.Value=="¥32.96","no double counting");
            var gpt=GroupUsageFormats.Gpt(new {status="ok",matched=true,usd="83.05",expiringUsd="5.50",expires="2028-03-22"}.ToMapForUsage());
            Assert(gpt.Value=="$83.05" && gpt.Detail.Contains("$5.50") && gpt.Detail.Contains("2028-03-22"),
                "only the verified USD balance is displayed; an expiring grant is not added");
            Assert(GroupUsageFormats.Gpt(new {status="ok",matched=false,usd="83.05"}.ToMapForUsage()).Value=="—" &&
                GroupUsageFormats.Gpt(new {status="ok",matched=true,usd="5,50"}.ToMapForUsage()).Value=="—" &&
                GroupUsageFormats.Gpt(new {status="ok",matched=true,expiringUsd="7"}.ToMapForUsage()).Value=="—",
                "unmatched projects, malformed amounts and expiration notices never become balances");
            var zero=GroupUsageFormats.Gpt(new {status="ok",matched=true,usd="0"}.ToMapForUsage());
            Assert(zero.Value=="$0.00" && zero.Warning &&
                GroupUsageFormats.Gpt(new {status="ok",matched=true,usd="-0.002"}.ToMapForUsage()).Value=="-$0.002",
                "zero, fractional balances and debt are distinct from failed reads");
            Assert(GroupUsageFormats.Gpt(new {status="login",usd="100"}.ToMapForUsage()).WithWarning("额度耗尽").RefreshAt(15)==DateTime.MaxValue &&
                GroupUsageFormats.Gpt(new {status="mismatch",usd="100"}.ToMapForUsage()).Value=="核对组织",
                "do not reopen login pages or borrow the selected web account's balance");
            var multi=GroupUsageFormats.DeepSeek(new {is_available=false,balance_infos=new[] {
                new {currency="USD",total_balance="-0.25"},new {currency="CNY",total_balance="0.00"}}}.ToMapForUsage(),"工作台设置");
            Assert(multi.Value=="¥0.00 / $-0.25" && multi.Warning,"currencies must stay separate");
            Assert(GroupUsageFormats.DeepSeek(new {is_available=true,balance_infos=new[] {
                new {currency="USD",total_balance="?"}}}.ToMapForUsage(),"").Value=="—","invalid balance");
            var soon=DateTime.UtcNow.AddMinutes(1);
            var item=new UsageReading("54%","",false,soon);
            Assert(item.RefreshAt(15)==soon+GroupUsagePolicy.AfterReset && item.RefreshAt(0)==DateTime.MaxValue,"reset scheduling");
            Console.WriteLine("PASS quota units, time windows, settings, missing values, currencies and reset schedule");

            var counter=new UsageCounter();
            var service=new GroupUsageService(counter,true);
            var daily=service.Resolve("work").Result;
            var special=new UsageContext(15,UsageBrowser.Dedicated);
            var manual=new UsageContext(0,UsageBrowser.Daily);
            Assert(service.Query(UsageProvider.Codex,manual,false).Result.Value=="—" && counter.Calls==0,"manual starts no reads");
            var first=service.Query(UsageProvider.Codex,daily,false);
            Assert(Object.ReferenceEquals(first,service.Query(UsageProvider.Codex,daily,true)),"in-flight duplication");
            counter.Gate.Set();
            Assert(first.Result.Value=="54%" && Object.ReferenceEquals(first,service.Query(UsageProvider.Codex,special,false)),"local account shared");
            Assert(service.Query(UsageProvider.Gemini,daily,false).Result.Detail=="Daily" &&
                service.Query(UsageProvider.Gemini,special,false).Result.Detail=="Dedicated","Chrome scope isolation");
            var failure=service.Query(UsageProvider.DeepSeek,daily,false).Result;
            Assert(failure.Value=="—" && !failure.Detail.Contains("not-displayable") && counter.Calls==4,"error redaction");
            Assert(service.Query(UsageProvider.Codex,manual,true).Result.Value=="54%" && counter.Calls==5,"forced read");
            service.Invalidate(UsageProvider.Gemini);
            Assert(service.Query(UsageProvider.Gemini,manual,false).Result.Value=="—" && counter.Calls==5,"old account evicted");
            var reloads=0;
            service.SettingsChanged += delegate { ++reloads; };
            service.ReloadSettings();
            Assert(reloads==1,"settings refresh notification");
            var stopped=new GroupUsageService(counter,false);
            Assert(stopped.Query(UsageProvider.Codex,daily,true).Result.Value=="—" && counter.Calls==5,"no accounts in preview");
            var primary=new ApiKeys.GptProfileInfo {Id="primary", BalanceRevision="alpha", Status="当前使用"};
            var backup=new ApiKeys.GptProfileInfo {Id="backup", BalanceRevision="beta", Status="备用"};
            var changed=new ApiKeys.GptProfileInfo {Id="primary", BalanceRevision="gamma", Status="当前使用"};
            var primaryRead=service.Query(UsageProvider.Gpt,new UsageContext(15, UsageBrowser.Daily, primary),false);
            Assert(primaryRead.Result.Value=="54%" && Object.ReferenceEquals(primaryRead,
                service.Query(UsageProvider.Gpt,new UsageContext(15, UsageBrowser.Dedicated,primary),false)),
                "settings and groups share one billing read, independent of the Gemini browser");
            Assert(service.Query(UsageProvider.Gpt,new UsageContext(0,UsageBrowser.Daily,backup),false).Result.Value=="—" &&
                service.Query(UsageProvider.Gpt,new UsageContext(0,UsageBrowser.Daily,changed),false).Result.Value=="—" &&
                counter.Calls==6, "do not carry a balance across slots or key replacement");
            service.Invalidate(UsageProvider.Gpt);
            Assert(service.Query(UsageProvider.Gpt,new UsageContext(0,UsageBrowser.Daily,primary),false).Result.Value=="—",
                "all GPT account scopes are evicted on credential changes");
            counter.Gate.Dispose();
            Console.WriteLine("PASS concurrent read sharing, profile separation, manual refresh and error isolation");

            using (var services=new AppServices(store,startPolling:false)) {
                if (Application.Current==null) new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
                var window=new MainWindow(services);
                var before=services.Dispatch.Read().Count;
                window.CheckUsageStrip(Root,settings,codex,gemini,deep,gpt,Assert);
                Assert(services.Dispatch.Read().Count==before,"usage strip must never dispatch");
                window.Close();
            }
            Console.WriteLine("PASS headless WPF usage strip, narrow wrap, unchanged transient notices and no dispatch");
            return 0;
        }

        private static object ToMapForUsage(this object value)
        {
            return GroupUsageFormats.Parse(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(value));
        }
    }

    public partial class MainWindow
    {
        internal void CheckUsageStrip(string output,ModelSettings settings,UsageReading codex,UsageReading gemini,
            UsageReading balance,UsageReading gpt,Action<bool,string> expect)
        {
            var strip=new GroupUsageStrip(this,()=>"test");
            strip.Show(UsageProvider.Codex,codex);
            strip.Show(UsageProvider.Gemini,gemini);
            strip.Show(UsageProvider.DeepSeek,balance);
            strip.Show(UsageProvider.Gpt,gpt);
            var surface=new Border {Background=Brushes.White,Padding=new Thickness(10,4,10,4),Child=strip.Root};
            expect(strip.Notice.Visibility==Visibility.Collapsed,"permanent notice must be absent");
            expect(AutomationProperties.GetAutomationId(strip.Refresh)=="group-usage-refresh","accessible refresh");
            CaptureContract(surface,Path.Combine(output,"usage.png"),620,38);
            var stripRow=(WrapPanel)strip.Root.Children[1];
            expect(stripRow.RenderSize.Height<=28 && stripRow.Children.Count==4,"four accounts in a compact row");
            CaptureContract(surface,Path.Combine(output,"usage-narrow.png"),320,72);
            expect(stripRow.RenderSize.Height>28 && stripRow.RenderSize.Height<=60,"wrap on narrow panels");
            strip.Text="已撤回，未发送。";
            expect(strip.Notice.Visibility==Visibility.Visible && strip.Notice.Text.Contains("撤回"),"transient warnings");
            strip.Text="";
            expect(strip.Notice.Visibility==Visibility.Collapsed,"dismiss transient warnings");
            var card=BuildGroupUsageSettings(settings);
            expect(card!=null,"settings card");
        }
    }
}
