// SPDX-License-Identifier: Apache-2.0

using System;
using System.Security;

namespace NetDisc.Core.Autostart;

/// <summary>
/// Builds the Task Scheduler XML for the logon task.
/// </summary>
/// <remarks>
/// The task runs as the given user at logon with the highest available
/// privilege and no execution time limit: the tray is a long-running process,
/// and the default limit of 72 hours would stop it on the third day. The
/// executable path is quoted and XML-escaped, and the principal is named by SID
/// so that no user name is written to disk.
/// </remarks>
public static class LogonTaskXml
{
    /// <summary>Builds the document for <paramref name="executablePath"/> and <paramref name="userSid"/>.</summary>
    public static string Build(string executablePath, string userSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);

        var command = SecurityElement.Escape("\"" + executablePath + "\"");
        var sid = SecurityElement.Escape(userSid);

        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>NetDisc Tray</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{sid}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>--autostart</Arguments>
                </Exec>
              </Actions>
            </Task>
            """);
    }
}
