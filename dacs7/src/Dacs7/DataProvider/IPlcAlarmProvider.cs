// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Dacs7.Alarms;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Dacs7.DataProvider
{
    /// <summary>
    /// Optional provider of the alarms (ALARM_S / ALARM_SQ messages) a <see cref="Dacs7Server"/> reports.
    /// Assign it to <see cref="Dacs7Server.AlarmProvider"/>, or let the <see cref="IPlcDataProvider"/> given to the
    /// server implement it as well.
    /// The server answers the pending alarm query (user data cpu function 0x13) with <see cref="GetPendingAlarmsAsync"/>,
    /// pushes every <see cref="AlarmChanged"/> to the connections which registered for alarm updates (user data cpu
    /// function 0x02 "message service") and forwards an acknowledgement of a client (cpu function 0x0b) to
    /// <see cref="AcknowledgeAsync"/>.
    /// </summary>
    public interface IPlcAlarmProvider
    {
        /// <summary>
        /// Raised when an alarm comes, goes or is acknowledged. The server pushes it as an alarm indication
        /// (ALARM_S 0x12, ALARM_SQ 0x11 or ALARM ack 0x0c) to every connection which registered for alarm updates.
        /// </summary>
        event EventHandler<PlcAlarmChangedEventArgs> AlarmChanged;

        /// <summary>
        /// Returns the alarms which are currently pending (coming, or gone but not yet acknowledged).
        /// </summary>
        Task<IEnumerable<PlcAlarmState>> GetPendingAlarmsAsync();

        /// <summary>
        /// Called when a client acknowledges an alarm. Return false if the alarm is unknown, the client then gets a
        /// negative result for it. The provider raises <see cref="AlarmChanged"/> with
        /// <see cref="PlcAlarmChange.Acknowledged"/> itself, so the acknowledgement reaches every registered client.
        /// </summary>
        /// <param name="eventId">The event id (message number) of the alarm.</param>
        /// <param name="acknowledgeComing">The client acknowledges the coming state.</param>
        /// <param name="acknowledgeGoing">The client acknowledges the going state.</param>
        Task<bool> AcknowledgeAsync(uint eventId, bool acknowledgeComing, bool acknowledgeGoing);
    }

    /// <summary>
    /// The kind of change of an alarm.
    /// </summary>
    public enum PlcAlarmChange
    {
        /// <summary>The alarm came (signal state 1).</summary>
        Coming,
        /// <summary>The alarm went (signal state 0).</summary>
        Going,
        /// <summary>The alarm was acknowledged.</summary>
        Acknowledged
    }

    /// <summary>
    /// The state of one alarm as the server reports it.
    /// </summary>
    public sealed class PlcAlarmState
    {
        /// <summary>
        /// The longest associated value the server sends (a pending alarm entry carries it twice and has a one byte
        /// length). An alarm with a longer value is left out of the pending alarms and not pushed, which is logged.
        /// </summary>
        public const int MaxAssociatedValueLength = 108;

        /// <summary>
        /// The event id (message number) of the alarm, e.g. 0x60000001. Clients report it as <see cref="IPlcAlarm.MsgNumber"/>,
        /// its low word as <see cref="IPlcAlarm.Id"/>.
        /// </summary>
        public uint EventId { get; set; }

        /// <summary>
        /// <see cref="AlarmMessageType.AlarmS"/> (SFC 18, acknowledged implicitly) or <see cref="AlarmMessageType.AlarmSQ"/>
        /// (SFC 17, has to be acknowledged). It selects the subfunction of the pushed indication.
        /// </summary>
        public AlarmMessageType Type { get; set; } = AlarmMessageType.AlarmS;

        /// <summary>True while the alarm is coming (signal state 1), false after it went.</summary>
        public bool IsComing { get; set; }

        /// <summary>The time the alarm came.</summary>
        public DateTime ComingTimestamp { get; set; }

        /// <summary>The time the alarm went, default while it did not go.</summary>
        public DateTime GoingTimestamp { get; set; }

        /// <summary>The coming state is acknowledged.</summary>
        public bool ComingAcknowledged { get; set; }

        /// <summary>The going state is acknowledged.</summary>
        public bool GoingAcknowledged { get; set; }

        /// <summary>
        /// The associated value (SD_1) of the alarm, or null. A value of 2 or 4 bytes is sent as WORD / DWORD
        /// (length in bits, like a plc does), other lengths as octet string.
        /// </summary>
        public byte[] AssociatedValue { get; set; }

        /// <summary>Creates a copy of this state.</summary>
        public PlcAlarmState Clone()
        {
            PlcAlarmState copy = (PlcAlarmState)MemberwiseClone();
            copy.AssociatedValue = AssociatedValue == null ? null : (byte[])AssociatedValue.Clone();
            return copy;
        }
    }

    /// <summary>
    /// Arguments of <see cref="IPlcAlarmProvider.AlarmChanged"/>.
    /// </summary>
    public sealed class PlcAlarmChangedEventArgs : EventArgs
    {
        /// <summary>Creates the arguments of an alarm change.</summary>
        /// <param name="change">What happened.</param>
        /// <param name="alarm">The state of the alarm after the change.</param>
        /// <param name="timestamp">The time of the change, which is the timestamp of the pushed indication.</param>
        public PlcAlarmChangedEventArgs(PlcAlarmChange change, PlcAlarmState alarm, DateTime timestamp)
        {
            Change = change;
            Alarm = alarm ?? throw new ArgumentNullException(nameof(alarm));
            Timestamp = timestamp;
        }

        /// <summary>What happened.</summary>
        public PlcAlarmChange Change { get; }

        /// <summary>The state of the alarm after the change.</summary>
        public PlcAlarmState Alarm { get; }

        /// <summary>The time of the change.</summary>
        public DateTime Timestamp { get; }
    }
}
