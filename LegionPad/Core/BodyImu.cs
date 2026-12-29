using System;
using System.Numerics;
using Windows.Devices.Sensors;

namespace LegionPad.Core;

/// <summary>
/// The Legion Go's built-in gyro/accelerometer through the Windows sensor API,
/// returned directly in DualShock 4 axes: X = pitch, Y = yaw, Z = roll.
///
/// The panel (and the sensor) are natively portrait, so the Windows axes are rotated relative
/// to the way the Go is held. Measured on a Legion Go with Handheld Companion's axis settings:
///   physical yaw showed up as roll, pitch as yaw, roll as pitch.
/// Fix = one consistent rotation applied to both gyro and accel:
///   gyro  out = (-wY, -wZ, -wX)     (HC's gyro sign convention kept: g_device = -g_windows)
///   accel out = ( aY,  aZ,  aX)
/// </summary>
public sealed class BodyImu : IDisposable
{
    // Legion Go body sensor spikes; Handheld Companion (LegionGoTablet: SetCalibrationThreshold(124, 2))
    // ignores any gyro axis reading at or above 124 °/s and keeps the previous value.
    private const double GyroSpikeLimit = 124.0;

    private Gyrometer? _gyro;
    private Accelerometer? _accel;

    private readonly object _lock = new();
    private double _wx, _wy, _wz;   // raw Windows gyro, °/s
    private double _ax, _ay, _az;   // raw Windows accel, g

    public bool Available => _gyro is not null && _accel is not null;

    public void Start(uint reportIntervalMs)
    {
        try
        {
            _gyro = Gyrometer.GetDefault();
            _accel = Accelerometer.GetDefault();
        }
        catch
        {
            _gyro = null;
            _accel = null;
        }

        if (_gyro is not null)
        {
            _gyro.ReportInterval = Math.Max(_gyro.MinimumReportInterval, reportIntervalMs);
            _gyro.ReadingChanged += Gyro_ReadingChanged;
        }

        if (_accel is not null)
        {
            _accel.ReportInterval = Math.Max(_accel.MinimumReportInterval, reportIntervalMs);
            _accel.ReadingChanged += Accel_ReadingChanged;
        }
    }

    /// <summary>Gyro (°/s) and accel (g) in DS4 axes: X pitch, Y yaw, Z roll.</summary>
    public void Read(out Vector3 gyro, out Vector3 accel)
    {
        lock (_lock)
        {
            // v1.9, from testing on the device: pitch, yaw and roll all inverted vs v1.8.
            // (accel X/Y fix is applied once, in Engine)
            gyro = new Vector3((float)_wy, (float)_wz, (float)_wx);
            accel = new Vector3((float)_ay, (float)_az, (float)_ax);
        }
    }

    private void Gyro_ReadingChanged(Gyrometer sender, GyrometerReadingChangedEventArgs args)
    {
        GyrometerReading r = args.Reading;
        lock (_lock)
        {
            if (Math.Abs(r.AngularVelocityX) < GyroSpikeLimit) _wx = r.AngularVelocityX;
            if (Math.Abs(r.AngularVelocityY) < GyroSpikeLimit) _wy = r.AngularVelocityY;
            if (Math.Abs(r.AngularVelocityZ) < GyroSpikeLimit) _wz = r.AngularVelocityZ;
        }
    }

    private void Accel_ReadingChanged(Accelerometer sender, AccelerometerReadingChangedEventArgs args)
    {
        AccelerometerReading r = args.Reading;
        lock (_lock)
        {
            _ax = r.AccelerationX;
            _ay = r.AccelerationY;
            _az = r.AccelerationZ;
        }
    }

    public void Dispose()
    {
        if (_gyro is not null)
        {
            _gyro.ReadingChanged -= Gyro_ReadingChanged;
            _gyro.ReportInterval = 0;
        }
        if (_accel is not null)
        {
            _accel.ReadingChanged -= Accel_ReadingChanged;
            _accel.ReportInterval = 0;
        }
        _gyro = null;
        _accel = null;
    }
}
