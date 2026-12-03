using System;
using System.IO;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public sealed class AppServices : IDisposable
    {
        private readonly WorkStore store;
        private readonly DispatcherTimer timer;
        private string revision;
        private DateTime date;

        internal AppServices(WorkStore store)
        {
            this.store = store;
            Dispatch = new DispatchQueue(store);
            revision = ReadRevision();
            date = Today;
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            timer.Tick += OnTick;
            timer.Start();
        }

        public DateTime Today { get { return WorkStore.Now.Date; } }
        public string DataDirectory { get { return store.DirectoryPath; } }
        internal DispatchQueue Dispatch { get; private set; }
        public event EventHandler Changed;

        public WorkSummary Read(DateTime date) { return store.Read(date); }

        public WorkEvent Save(WorkEvent draft)
        {
            var result = store.Save(draft);
            NotifyIfChanged();
            return result;
        }

        public ImportResult Import(string path)
        {
            var result = store.Import(path);
            NotifyIfChanged();
            return result;
        }

        internal void Export(string path) { store.Export(path); }

        private void OnTick(object sender, EventArgs args) { NotifyIfChanged(); }

        private void NotifyIfChanged()
        {
            string current;
            try { current = ReadRevision(); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            var now = Today;
            if (current == revision && now == date) return;
            revision = current;
            date = now;
            var changed = Changed;
            if (changed != null) changed(this, EventArgs.Empty);
        }

        private string ReadRevision() { return store.Revision() + "|" + Dispatch.Revision(); }

        public void Dispose()
        {
            timer.Stop();
            timer.Tick -= OnTick;
        }
    }
}
