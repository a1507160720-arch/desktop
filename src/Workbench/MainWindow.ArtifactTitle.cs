using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private void OpenArtifactTitleDialog(Window owner, string workId, ConversationMessage node, Action onApplied)
        {
            if (_services.UsesDemoData || Program.IsDesignPreview) return;
            int limit = ArtifactTitle.Limit;
            var dialog = new Window { Title = "DeepSeek 节点短标题", Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 530, MinWidth = 460, SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
                Background = CreateBrush("#F8FAFC") };
            var body = new StackPanel { Margin = new Thickness(17) };
            body.Children.Add(FollowHeading("只发送手填的一句非敏感需求"));
            body.Children.Add(FollowText("原提问、回复、工作标识、附件和路径都不会自动发送。"));
            body.Children.Add(FollowText("请勿输入病历、姓名、文件名、账号、编号、路径、链接或密钥。仅输入你确认可交给外部服务的通用短句。"));
            var phrase = new TextBox { MaxLength = 96, Margin = new Thickness(0, 8, 0, 5), Padding = new Thickness(5) };
            AutomationProperties.SetName(phrase, "可发送的非敏感需求短句");
            body.Children.Add(phrase);
            var result = FollowText("只生成概括，最多 " + limit + " 字。", "#475569");
            result.Margin = new Thickness(0, 4, 0, 6);
            body.Children.Add(result);
            var buttons = new WrapPanel();
            var send = MakeActionButton("预览即将发送的短句", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            var apply = MakeActionButton("应用于当前节点", "#2563EB", "#FFFFFF", "#2563EB");
            var cancel = MakeActionButton("关闭", "#FFFFFF", "#334155", "#CBD5E1");
            apply.Margin = new Thickness(6, 0, 0, 0);
            cancel.Margin = new Thickness(6, 0, 0, 0);
            apply.IsEnabled = false;
            buttons.Children.Add(send);
            buttons.Children.Add(apply);
            buttons.Children.Add(cancel);
            body.Children.Add(buttons);
            dialog.Content = body;
            string suggestion = null;
            bool busy = false;
            dialog.Closing += (sender, args) => { if (busy) args.Cancel = true; };
            cancel.Click += delegate { dialog.Close(); };
            phrase.TextChanged += delegate {
                suggestion = null;
                apply.IsEnabled = false;
                result.Text = "只会发送这句手填文字，不会自动发送看板内容。";
            };
            send.Click += async delegate {
                var vetted = phrase.Text.Trim();
                if (!DeepSeekArtifactTitle.ValidSafePhrase(vetted))
                {
                    result.Text = "请输入最多 48 字的非敏感短句，不接受路径、链接或长编号。";
                    return;
                }
                var choice = MessageBox.Show(dialog,
                    "接收方：DeepSeek API（api.deepseek.com）\n\n唯一将发送的用户内容：\n" + vetted +
                    "\n\n请确认不含隐私、研究资料或凭证，并同意发出这次可能计费的请求。阶段和文件不会发送。",
                    "确认发送一次", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (choice != MessageBoxResult.Yes) return;
                busy = true;
                phrase.IsEnabled = send.IsEnabled = cancel.IsEnabled = apply.IsEnabled = false;
                result.Text = "等待 DeepSeek 建议…";
                suggestion = null;
                try
                {
                    suggestion = await Task.Run(() => DeepSeekArtifactTitle.Suggest(vetted, limit, true, DeepSeekArtifactTitle.SendOfficial,
                        ModelSettings.Read(_services.DataDirectory).DeepSeek));
                    result.Text = "建议：" + ArtifactTitle.Compose(suggestion) + "。尚未应用。";
                    apply.IsEnabled = true;
                }
                catch (InvalidOperationException error) { result.Text = error.Message; }
                catch (InvalidDataException error) { result.Text = error.Message; }
                catch (Exception) { result.Text = "未能获得 DeepSeek 建议。本次未保存。"; }
                finally
                {
                    busy = false;
                    phrase.IsEnabled = send.IsEnabled = cancel.IsEnabled = true;
                }
            };
            apply.Click += delegate {
                if (suggestion == null) return;
                try
                {
                    var active = _services.Conversation.CodexOutputs(workId).Replies.SingleOrDefault(r => r.Id == node.Id);
                    if (active == null) { result.Text = "这条文档节点不再有效。请回到看板核对，本次未保存。"; return; }
                    ArtifactTitle.Save(_services.DataDirectory, workId, node.Id, suggestion, limit);
                    onApplied();
                    dialog.Close();
                    RefreshView();
                }
                catch (IOException) { result.Text = "无法保存短标题。"; }
                catch (UnauthorizedAccessException) { result.Text = "没有本机标题保存权限。"; }
                catch (InvalidDataException) { result.Text = "本机记录或短标题不符合格式。"; }
            };
            dialog.ShowDialog();
        }
    }
}