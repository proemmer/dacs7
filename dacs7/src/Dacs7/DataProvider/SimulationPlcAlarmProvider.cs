// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Dacs7.Alarms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Dacs7.DataProvider
{
    /// <summary>
    /// An in memory <see cref="IPlcAlarmProvider"/>: alarms are raised and cleared by code, the state is kept like a plc does.
    /// An <see cref="AlarmMessageType.AlarmS"/> needs no acknowledgement (both acknowledge states are set), an
    /// <see cref="AlarmMessageType.AlarmSQ"/> stays pending after it went until it was acknowledged.
    /// <see cref="AlarmChanged"/> is raised inside the lock of the provider, so the changes reach the handlers in the
    /// order they happened; a handler must not block and must not call back into the provider synchronously
    /// (the handler of <see cref="Dacs7Server"/> only queues the change).
    /// </summary>
    public class SimulationPlcAlarmProvider : IPlcAlarmProvider
    {
        private readonly object _lock = new();
        private readonly Dictionary<uint, PlcAlarmState> _alarms = new();

        /// <inheritdoc/>
        public event EventHandler<PlcAlarmChangedEventArgs> AlarmChanged;

        /// <summary>
        /// The alarm comes. A coming alarm which is already coming only updates the associated value.
        /// </summary>
        /// <param name="eventId">The event id (message number).</param>
        /// <param name="type">ALARM_S (no acknowledgement) or ALARM_SQ (has to be acknowledged).</param>
        /// <param name="associatedValue">The associated value or null.</param>
        /// <param name="timestamp">The time it came, now if not given.</param>
        /// <returns>The state after the change.</returns>
        public PlcAlarmState Raise(uint eventId, AlarmMessageType type = AlarmMessageType.AlarmS, byte[] associatedValue = null, DateTime? timestamp = null)
        {
            DateTime ts = timestamp ?? DateTime.Now;
            PlcAlarmState snapshot;
            lock (_lock)
            {
                bool implicitAck = type != AlarmMessageType.AlarmSQ;
                PlcAlarmState alarm = new()
                {
                    EventId = eventId,
                    Type = type,
                    IsComing = true,
                    ComingTimestamp = ts,
                    ComingAcknowledged = implicitAck,
                    GoingAcknowledged = implicitAck,
                    AssociatedValue = associatedValue
                };
                _alarms[eventId] = alarm;
                snapshot = alarm.Clone();
                OnAlarmChanged(new PlcAlarmChangedEventArgs(PlcAlarmChange.Coming, snapshot, ts));
            }
            return snapshot;
        }

        /// <summary>
        /// The alarm goes. It is removed from the pending alarms, unless it still has to be acknowledged.
        /// </summary>
        /// <param name="eventId">The event id (message number).</param>
        /// <param name="timestamp">The time it went, now if not given.</param>
        /// <returns>False if the alarm is not coming.</returns>
        public bool Clear(uint eventId, DateTime? timestamp = null)
        {
            DateTime ts = timestamp ?? DateTime.Now;
            PlcAlarmState snapshot;
            lock (_lock)
            {
                if (!_alarms.TryGetValue(eventId, out PlcAlarmState alarm) || !alarm.IsComing)
                {
                    return false;
                }
                alarm.IsComing = false;
                alarm.GoingTimestamp = ts;
                if (alarm.Type == AlarmMessageType.AlarmSQ)
                {
                    alarm.GoingAcknowledged = false;
                }
                RemoveIfDone(alarm);
                snapshot = alarm.Clone();
                OnAlarmChanged(new PlcAlarmChangedEventArgs(PlcAlarmChange.Going, snapshot, ts));
            }
            return true;
        }

        /// <summary>
        /// Acknowledges an alarm, as if a client did it.
        /// </summary>
        public Task<bool> AcknowledgeAsync(uint eventId, bool acknowledgeComing, bool acknowledgeGoing)
        {
            DateTime ts = DateTime.Now;
            PlcAlarmState snapshot;
            lock (_lock)
            {
                if (!_alarms.TryGetValue(eventId, out PlcAlarmState alarm))
                {
                    return Task.FromResult(false);
                }
                bool all = !acknowledgeComing && !acknowledgeGoing; // nothing named: acknowledge what is open
                if (acknowledgeComing || all)
                {
                    alarm.ComingAcknowledged = true;
                }
                if ((acknowledgeGoing || all) && !alarm.IsComing)
                {
                    alarm.GoingAcknowledged = true;
                }
                RemoveIfDone(alarm);
                snapshot = alarm.Clone();
                OnAlarmChanged(new PlcAlarmChangedEventArgs(PlcAlarmChange.Acknowledged, snapshot, ts));
            }
            return Task.FromResult(true);
        }

        /// <inheritdoc/>
        public Task<IEnumerable<PlcAlarmState>> GetPendingAlarmsAsync()
        {
            lock (_lock)
            {
                return Task.FromResult<IEnumerable<PlcAlarmState>>(_alarms.Values.Select(a => a.Clone()).ToList());
            }
        }

        private void RemoveIfDone(PlcAlarmState alarm)
        {
            if (!alarm.IsComing && alarm.ComingAcknowledged && alarm.GoingAcknowledged)
            {
                _alarms.Remove(alarm.EventId);
            }
        }

        /// <summary>
        /// Raises <see cref="AlarmChanged"/>.
        /// </summary>
        protected virtual void OnAlarmChanged(PlcAlarmChangedEventArgs e)
        {
            AlarmChanged?.Invoke(this, e);
        }
    }
}
