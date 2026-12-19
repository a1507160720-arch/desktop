using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    internal sealed partial class CodexDirectDelivery
    {
        // Ephemeral threads have no history. Notifications can arrive before the turn/start response.
        internal sealed class MonitorTemporaryTurn
        {
            private readonly string thread;
            private string turn;
            private bool acknowledged;
            private readonly Dictionary<string,object> items=new Dictionary<string,object>(StringComparer.Ordinal);
            internal bool Completed { get; private set; }

            internal MonitorTemporaryTurn(string threadId)
            {
                if(String.IsNullOrWhiteSpace(threadId)) throw new InvalidDataException("缺少临时监控会话编号。");
                thread=threadId;
            }

            private void MatchTurn(string id)
            {
                if(String.IsNullOrWhiteSpace(id) || (turn!=null && turn!=id))
                    throw new InvalidDataException("临时判断回合编号不匹配，未采纳。");
                turn=id;
            }

            internal void Bind(string id)
            {
                MatchTurn(id);
                acknowledged=true;
            }

            private void Collect(object item,bool complete)
            {
                string kind=Field(item,"type") as string;
                if(kind!="userMessage" && (kind!="agentMessage" || !complete || Equals(Field(item,"phase"),"commentary")))
                    return;
                string id=Field(item,"id") as string;
                string text=kind=="userMessage" ? UserText(item) : Field(item,"text") as string;
                if(String.IsNullOrWhiteSpace(id) || String.IsNullOrWhiteSpace(text))
                    throw new InvalidDataException("临时判断回执缺少消息编号或正文。");
                object prior;
                if(items.TryGetValue(id,out prior))
                {
                    if(Equals(Field(prior,"type"),kind) &&
                        (kind=="userMessage" ? UserText(prior) : Field(prior,"text") as string)==text) return;
                    throw new InvalidDataException("临时判断同一条消息内容不一致。");
                }
                if(items.Values.Any(i=>Equals(Field(i,"type"),kind)))
                    throw new InvalidDataException("临时判断的提问或答复不唯一。");
                items.Add(id,item);
            }

            internal void Observe(string method,object data)
            {
                if(!Equals(Field(data,"threadId"),thread)) return;
                if(method=="item/started" || method=="item/completed")
                {
                    MatchTurn(Field(data,"turnId") as string);
                    Collect(Field(data,"item"),method=="item/completed");
                }
                else if(method=="turn/started" || method=="turn/completed")
                {
                    var value=Field(data,"turn");
                    MatchTurn(Field(value,"id") as string);
                    bool finished=method=="turn/completed";
                    if(finished && (!Equals(Field(value,"status"),"completed") || Field(value,"error")!=null))
                        throw new InvalidDataException("临时只读判断未正常完成，未重发。");
                    foreach(var item in Field(value,"items") as object[] ?? new object[0]) Collect(item,finished);
                    if(finished) Completed=true;
                }
            }

            internal object Finish()
            {
                if(!acknowledged || !Completed || items.Count!=2)
                    throw new InvalidDataException("临时判断未收到完整的提问、答复和完成回执，未重发。");
                return new Dictionary<string,object> { {"id",turn},{"status","completed"},{"items",items.Values.ToArray()} };
            }
        }
    }
}
