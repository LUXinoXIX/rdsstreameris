using System.Diagnostics;
using System.Drawing.Printing;

namespace Rsx.PrintAgent;

/// <summary>Ikona v lište (bez hlavného okna) + lokálny HTTP server na 127.0.0.1.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly AgentSettings _settings;
    private readonly LocalServer _server;
    private readonly ToolStripMenuItem _status;
    private readonly ToolStripMenuItem _printers;
    private readonly ToolStripMenuItem _card;
    private readonly SynchronizationContext _ui;

    public TrayContext(AgentSettings settings)
    {
        _settings = settings;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _status = new ToolStripMenuItem("Tlačový agent sa spúšťa…") { Enabled = false };
        _printers = new ToolStripMenuItem("Tlačiareň");
        _printers.DropDownOpening += (_, _) => FillPrinters();
        FillPrinters();

        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        _card = new ToolStripMenuItem(CardText(0)) { Enabled = false };
        menu.Items.Add(_card);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_printers);
        if (!string.IsNullOrEmpty(settings.PortalUrl))
            menu.Items.Add("Otvoriť portál", null, (_, _) => Process.Start(new ProcessStartInfo(settings.PortalUrl!) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Ukončiť", null, (_, _) => ExitThread());

        _icon = new NotifyIcon { Icon = SystemIcons.Application, Text = "Tlačový agent portálu", ContextMenuStrip = menu, Visible = true };

        _server = new LocalServer(settings, OnPrint);
        _server.SmartCardChanged += n => _ui.Post(_ => _card.Text = CardText(n), null);
        try
        {
            _server.Start();
            _status.Text = $"Pripravený (port {settings.Port})" + (settings.AllowedOrigins.Count == 0 ? " – portál nie je nastavený" : "");
        }
        catch (Exception ex)
        {
            _status.Text = "Chyba: port je obsadený";
            _icon.ShowBalloonTip(8000, "Tlačový agent", $"Nepodarilo sa otvoriť port {settings.Port}: {ex.Message}", ToolTipIcon.Error);
        }
    }

    private string CardText(int sessions) =>
        !_settings.SmartCard ? "Čítačka kariet: vypnutá"
        : _settings.AllowedOrigins.Count == 0 ? "Čítačka kariet: portál nie je nastavený"
        : sessions > 0 ? "Čítačka kariet: používa ju aplikácia z portálu"
        : "Čítačka kariet: pripravená";

    private void FillPrinters()
    {
        _printers.DropDownItems.Clear();
        var def = new ToolStripMenuItem("Predvolená tlačiareň systému") { Checked = string.IsNullOrEmpty(_settings.Printer) };
        def.Click += (_, _) => _settings.SavePrinter(null);
        _printers.DropDownItems.Add(def);
        _printers.DropDownItems.Add(new ToolStripSeparator());
        foreach (string p in PrinterSettings.InstalledPrinters)
        {
            var item = new ToolStripMenuItem(p) { Checked = string.Equals(p, _settings.Printer, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) => _settings.SavePrinter(p);
            _printers.DropDownItems.Add(item);
        }
    }

    private async Task<(bool Ok, string Message)> OnPrint(byte[] pdf, string title)
    {
        try
        {
            var printer = await PdfPrinter.PrintAsync(pdf, title, _settings.Printer);
            _ui.Post(_ => _icon.ShowBalloonTip(3000, "Tlač", $"„{title}“ odoslané na {printer}.", ToolTipIcon.Info), null);
            return (true, printer);
        }
        catch (Exception ex)
        {
            _ui.Post(_ => _icon.ShowBalloonTip(6000, "Tlač zlyhala", ex.Message, ToolTipIcon.Error), null);
            return (false, ex.Message);
        }
    }

    protected override void ExitThreadCore()
    {
        _server.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
