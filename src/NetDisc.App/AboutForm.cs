// SPDX-License-Identifier: Apache-2.0

using System;
using System.Drawing;
using System.Windows.Forms;
using NetDisc.Core;

namespace NetDisc.App;

/// <summary>
/// Small modal dialog with the product name, the build version and a clickable
/// link to the repository. Opening the link is delegated to the caller so the
/// tray keeps the single shell launch site.
/// </summary>
internal sealed class AboutForm : Form
{
    private readonly Action<string> _openLink;
    private readonly Font _titleFont;

    public AboutForm(string version, Action<string> openLink)
    {
        _openLink = openLink ?? throw new ArgumentNullException(nameof(openLink));

        Text = Strings.AboutTitle;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(460, 168);

        _titleFont = new Font(Font, FontStyle.Bold);

        var appName = new Label
        {
            Text = Strings.AppName,
            AutoSize = true,
            Location = new Point(16, 16),
            Font = _titleFont,
        };

        var versionLabel = new Label
        {
            Text = Strings.AboutVersion(version),
            AutoSize = true,
            Location = new Point(16, 46),
        };

        var link = new LinkLabel
        {
            Text = ProductInfo.RepositoryUrl,
            AutoSize = true,
            Location = new Point(16, 76),
        };
        link.LinkClicked += (_, _) => _openLink(ProductInfo.RepositoryUrl);

        var close = new Button
        {
            Text = Strings.AboutClose,
            DialogResult = DialogResult.OK,
            Size = new Size(88, 28),
            Location = new Point(ClientSize.Width - 16 - 88, ClientSize.Height - 16 - 28),
        };

        Controls.Add(appName);
        Controls.Add(versionLabel);
        Controls.Add(link);
        Controls.Add(close);
        AcceptButton = close;
        CancelButton = close;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _titleFont.Dispose();
        }

        base.Dispose(disposing);
    }
}
