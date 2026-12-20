namespace SkiTelemetry_Core;

public class SkiDataProcessor
{
    public event EventHandler<SkiTurn>? OnNewTurn;
    private readonly TurnDetector _detector = new();

    private CalibrationOffsets _leftOffsets = new();
    private CalibrationOffsets _rightOffsets = new();

    // Bias relativo AccX stimato a runtime (Left rispetto a Right)
    

    public int _stableFramesCount = 0;

    private class FilterState
    {
        public double AccX, AccY, AccZ, GyroX, GyroY, GyroZ, Roll;
        // Canale G dedicato: piu' rapido del canale usato per assetto/inclinazione.
        public double GAccX, GAccY, GAccZ;
        public Queue<double> AccXBuf = new(5);
        public Queue<double> AccYBuf = new(5);
        public Queue<double> AccZBuf = new(5);
        public bool IsInitialized = false;
        public readonly AttitudeFilter Attitude = new();
    }

    // Stima l'assetto con giroscopio + accelerometro (Mahony) e restituisce la
    // rotazione (twist) attorno all'asse longitudinale dello sci. Il beccheggio
    // resta uno "swing" e non entra nella misura dell'inclinazione laterale.
    private sealed class AttitudeFilter
    {
        private const double DegToRad = Math.PI / 180.0;
        private const double RadToDeg = 180.0 / Math.PI;
        private const double Kp = 3.0;
        private const double Ki = 0.1;

        private double _w = 1, _x, _y, _z;
        private double _ix, _iy, _iz;
        private bool _initialized;
        private double _rw = 1, _rx, _ry, _rz;


        // Asse longitudinale dello sci nel frame del sensore, ricavato dalla
        // posa di riferimento: asse = X x gravita' (orizzontale, perpendicolare
        // all'asse laterale X). Il beccheggio non ha componente su questo asse.
        private double _axisY, _axisZ = 1.0;

        public bool ReferencePending { get; set; } = true;

        public void Reset()
        {
            _w = 1; _x = _y = _z = 0;
            _ix = _iy = _iz = 0;
            _initialized = false;
            _rw = 1; _rx = _ry = _rz = 0;
            _axisY = 0; _axisZ = 1.0;
            ReferencePending = true;
        }

        /// <summary>Velocita' di rollio attorno all'asse longitudinale dello sci.</summary>
        public double RollRate(double gx, double gy, double gz)
            => gy * _axisY + gz * _axisZ;

        public void Update(double gx, double gy, double gz,
                           double ax, double ay, double az,
                           double dt, bool accTrusted)
        {
            double norm = Math.Sqrt(ax * ax + ay * ay + az * az);
            if (norm < 0.3) return;
            ax /= norm; ay /= norm; az /= norm;

            if (!_initialized)
            {
                InitFromGravity(ax, ay, az);
                _initialized = true;
            }

            if (ReferencePending)
            {
                _rw = _w; _rx = _x; _ry = _y; _rz = _z;
                ReferencePending = false;

                // asse = X x g0 = (0, -g0z, g0y)
                double axisNorm = Math.Sqrt(az * az + ay * ay);
                if (axisNorm > 0.2)
                {
                    _axisY = -az / axisNorm;
                    _axisZ = ay / axisNorm;
                }
            }

            var (ex, ey, ez) = RotateByConjugate(_w, _x, _y, _z, 0, 1, 0);

            // Errore = a_misurata x g_stimata: ruota la stima verso la misura.
            double cx = ay * ez - az * ey;
            double cy = az * ex - ax * ez;
            double cz = ax * ey - ay * ex;

            // Correzione accelerometrica solo quando il sensore e' fermo.
            // In movimento comanda il giroscopio: la correzione, se attiva,
            // rallenta la risposta di secondi.
            double gyroMagnitude = Math.Sqrt(gx * gx + gy * gy + gz * gz);
            bool stationary = accTrusted && gyroMagnitude < 1.0;
            // In movimento la correzione e' zero: il valore mostrato e' quello
            // integrato dal giroscopio, senza code. L'accelerometro interviene
            // solo da fermo per annullare la deriva.
            double kp = stationary ? Kp : 0.0;
            double ki = stationary ? Ki : 0.0;
            _ix += ki * cx * dt;
            _iy += ki * cy * dt;
            _iz += ki * cz * dt;

            double wx0 = gx * DegToRad;
            double wy0 = gy * DegToRad;
            double wz0 = gz * DegToRad;
            double wx = wx0 + kp * cx + _ix;
            double wy = wy0 + kp * cy + _iy;
            double wz = wz0 + kp * cz + _iz;

            double qw = _w, qx = _x, qy = _y, qz = _z;
            double dw = 0.5 * (-qx * wx - qy * wy - qz * wz) * dt;
            double dx = 0.5 * (qw * wx + qy * wz - qz * wy) * dt;
            double dy = 0.5 * (qw * wy + qz * wx - qx * wz) * dt;
            double dz = 0.5 * (qw * wz + qx * wy - qy * wx) * dt;

            _w = qw + dw; _x = qx + dx; _y = qy + dy; _z = qz + dz;
            double n = Math.Sqrt(_w * _w + _x * _x + _y * _y + _z * _z);
            if (n > 1e-9) { _w /= n; _x /= n; _y /= n; _z /= n; }

        }

        public double TwistZDegrees()
        {
            // q_rel = conj(q_ref) * q
            double rw = _rw * _w + _rx * _x + _ry * _y + _rz * _z;
            double rz = _rw * _z - _rx * _y + _ry * _x - _rz * _w;

            if (rw < 0) { rw = -rw; rz = -rz; }
            double angle = 2.0 * Math.Atan2(rz, rw) * RadToDeg;
            angle = ((angle + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
            return Math.Clamp(angle, -85.0, 85.0);
        }

        private void InitFromGravity(double ax, double ay, double az)
        {
            // Rotazione che porta la gravita' misurata (a) sull'up del mondo:
            // q* (0,1,0) q = a. L'asse e' a x up, non up x a.
            double cx = -az;
            double cz = ax;
            double s = Math.Sqrt(cx * cx + cz * cz);
            double angle = Math.Atan2(s, ay);

            if (s < 1e-6)
            {
                _w = 1; _x = _y = _z = 0;
                return;
            }

            double half = angle / 2.0;
            double sinHalf = Math.Sin(half) / s;
            _w = Math.Cos(half);
            _x = cx * sinHalf;
            _y = 0;
            _z = cz * sinHalf;
        }

        private static (double x, double y, double z) RotateByConjugate(
            double w, double x, double y, double z,
            double vx, double vy, double vz)
        {
            double tx = 2.0 * (-y * vz + z * vy);
            double ty = 2.0 * (-z * vx + x * vz);
            double tz = 2.0 * (-x * vy + y * vx);
            double rx = vx + w * tx + (-y * tz + z * ty);
            double ry = vy + w * ty + (-z * tx + x * tz);
            double rz = vz + w * tz + (-x * ty + y * tx);
            return (rx, ry, rz);
        }
    }
    private readonly FilterState _fL = new();
    private readonly FilterState _fR = new();

    // Coefficiente di smoothing (0.0 a 1.0). Più è basso, più è filtrato.
    private const double AccAlpha = 0.05;
    // Il canale G usa la stessa mediana anti-spike ma una EMA più rapida:
    // costante di tempo ~0.13 s a 50 Hz invece di ~0.4 s.
    private const double GAlpha = 0.15;
    private const double GyroAlpha = 0.10;
    

    private double _lastTimestampL = 0;
    private double _lastTimestampR = 0;

   

    public SkiDataProcessor()
    {
        _detector.OnTurnCompleted += OnTurnCompleted;
    }

    /// <summary>
    /// Punto di ingresso unico per i dati grezzi che arrivano dal sensore
    /// </summary>
    public void Process(SkiFrame rawFrame)
    {

        ApplyFilters(rawFrame.Left);
        ApplyFilters(rawFrame.Right);
       

        _detector.ProcessFrame(rawFrame);
    }



    private void ApplyFilters(SkiDataPoint p)
    {
        FilterState f = (p.Side == SensorSide.Left) ? _fL : _fR;
        CalibrationOffsets currentOffset = (p.Side == SensorSide.Left) ? _leftOffsets : _rightOffsets;

        // 1. CALIBRAZIONE: bias giroscopico e scala del modulo accelerometrico.
        // L'accelerometro misura la gravita', non un errore: non si sottrae la
        // posa. Si corregge solo la scala con un fattore uniforme per sensore,
        // che lascia invariata la direzione del vettore (assetto/inclinazione).
        p.GyroX -= (float)currentOffset.GyroX; p.GyroY -= (float)currentOffset.GyroY; p.GyroZ -= (float)currentOffset.GyroZ;
        //System.Diagnostics.Debug.WriteLine($"p.GyroZ: {p.GyroZ}");

        double accScale = currentOffset.AccScale;
        if (!double.IsFinite(accScale) || accScale <= 0.5 || accScale >= 1.5)
            accScale = 1.0;

        // 2. CLAMP DI SICUREZZA (Taglio spike da vibrazioni/ADC)
        p.AccX = (float)(Math.Clamp(p.AccX, -6.5f, 6.5f) * accScale);
        p.AccY = (float)(Math.Clamp(p.AccY, -6.5f, 6.5f) * accScale);
        p.AccZ = (float)(Math.Clamp(p.AccZ, -6.5f, 6.5f) * accScale);
        // Limite alto: serve solo a scartare spike, non a tagliare la rotazione
        // reale. A 200 °/s una inclinazione veloce veniva troncata e il valore
        // arrivava a destinazione con secondi di ritardo.
        p.GyroX = Math.Clamp(p.GyroX, -1000f, 1000f);
        p.GyroY = Math.Clamp(p.GyroY, -1000f, 1000f);
        p.GyroZ = Math.Clamp(p.GyroZ, -1000f, 1000f);


        // Calcolo Delta Time (protetto da divisione per zero o salti temporali)
        double dt;
        if (p.Side == SensorSide.Left)
        {
            dt = _lastTimestampL == 0 ? 0.02 : (p.Timestamp - _lastTimestampL) / 1000.0;
            _lastTimestampL = p.Timestamp;
        }
        else
        {
            dt = _lastTimestampR == 0 ? 0.02 : (p.Timestamp - _lastTimestampR) / 1000.0;
            _lastTimestampR = p.Timestamp;
        }
        dt = Math.Clamp(dt, 0.01, 0.05);
        
        // 3. INIZIALIZZAZIONE STATO FILTRO
        if (!f.IsInitialized)
        {
            f.AccX = p.AccX; f.AccY = p.AccY; f.AccZ = p.AccZ;
            f.GAccX = p.AccX; f.GAccY = p.AccY; f.GAccZ = p.AccZ;
            f.GyroX = p.GyroX; f.GyroY = p.GyroY; f.GyroZ = p.GyroZ;

            f.Attitude.Reset();
            f.Roll = 0;

            for (int i = 0; i < 5; i++)
            {
                f.AccXBuf.Enqueue(p.AccX);
                f.AccYBuf.Enqueue(p.AccY);
                f.AccZBuf.Enqueue(p.AccZ);
            }
            f.IsInitialized = true;
            p.SmoothRoll = f.Roll;
            p.SmoothAccX = f.AccX;
            p.SmoothAccY = f.AccY;
            p.SmoothAccZ = f.AccZ;
            p.SmoothGyroX = f.GyroX;
            p.SmoothGyroY = f.GyroY;
            p.SmoothGyroZ = f.GyroZ;
            p.AdjustedG = Math.Sqrt(p.AccX * p.AccX + p.AccY * p.AccY + p.AccZ * p.AccZ);
            return;
        }

        // 4. FILTRAGGIO ACCELEROMETRO (Mediana 5 campioni + EMA)
        double maX = PushAndMedian(f.AccXBuf, p.AccX);
        double maY = PushAndMedian(f.AccYBuf, p.AccY);
        double maZ = PushAndMedian(f.AccZBuf, p.AccZ);

        p.SmoothAccX = f.AccX = f.AccX + AccAlpha * (maX - f.AccX);
        p.SmoothAccY = f.AccY = f.AccY + AccAlpha * (maY - f.AccY);
        p.SmoothAccZ = f.AccZ = f.AccZ + AccAlpha * (maZ - f.AccZ);

        // Canale G: stessa mediana anti-spike, EMA più rapida.
        f.GAccX += GAlpha * (maX - f.GAccX);
        f.GAccY += GAlpha * (maY - f.GAccY);
        f.GAccZ += GAlpha * (maZ - f.GAccZ);

        // 5. FILTRAGGIO GIROSCOPIO (EMA)
        p.SmoothGyroX = f.GyroX = f.GyroX + GyroAlpha * (p.GyroX - f.GyroX);
        p.SmoothGyroY = f.GyroY = f.GyroY + GyroAlpha * (p.GyroY - f.GyroY);
        p.SmoothGyroZ = f.GyroZ = f.GyroZ + GyroAlpha * (p.GyroZ - f.GyroZ);

        //6. G-Force Adjuster
        double rawG = Math.Sqrt(p.SmoothAccX * p.SmoothAccX + p.SmoothAccY * p.SmoothAccY + p.SmoothAccZ * p.SmoothAccZ);
        p.AdjustedG = Math.Sqrt(f.GAccX * f.GAccX + f.GAccY * f.GAccY + f.GAccZ * f.GAccZ);

        // 7. INCLINAZIONE: rotazione attorno all'asse longitudinale (twist).
        // Il giroscopio segue la rotazione; l'accelerometro corregge la deriva solo
        // quando il modulo e' vicino a 1 g, perche' in curva misura anche la centrifuga.
        bool accTrusted = Math.Abs(rawG - 1.0) < 0.15;
        f.Attitude.Update(
            p.GyroX, p.GyroY, p.GyroZ,
            p.SmoothAccX, p.SmoothAccY, p.SmoothAccZ,
            dt, accTrusted);
        // Valore mostrato: integrale del giroscopio attorno all'asse dello sci.
        // E' intrinsecamente istantaneo: nessuna correzione lo tira indietro.
        double rollRate = f.Attitude.RollRate(p.GyroX, p.GyroY, p.GyroZ);
        f.Roll += rollRate * dt;

        // Correzione di deriva lentissima, solo da fermo: 0.05 deg/s. Non e'
        // visibile dopo un movimento, ma annulla il bias residuo nel tempo.
        double attitudeRoll = f.Attitude.TwistZDegrees();
        bool stillForCorrection = accTrusted &&
            Math.Sqrt(p.GyroX * p.GyroX + p.GyroY * p.GyroY + p.GyroZ * p.GyroZ) < 3.0;
        if (stillForCorrection)
        {
            double diff = attitudeRoll - f.Roll;
            diff = ((diff + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
            f.Roll += 0.05 * diff * dt;
        }
        else
        {
            // Correzione lenta di deriva basata sul modulo del carico.
            // In carving la direzione dell'accelerometro resta lungo la normale
            // dello sci (accRoll ~ 0) mentre il modulo vale 1/cos(angolo):
            // usiamo il modulo come riferimento assoluto. Vicino a 1 g, se anche
            // la direzione conferma lo sci piatto, il riferimento e' 0.
            // I gate sulla direzione evitano di tirare a zero una posa inclinata
            // tenuta in mano (banco di prova).
            // La correzione si attiva solo durante un rollio vero: un beccheggio
            // puro muove soprattutto il giroscopio X e non deve modificare il
            // rollio mostrato.
            const double LoadMin = 1.05;
            const double LoadMax = 2.2;
            const double FlatMin = 0.92;
            const double FlatMax = 1.05;
            const double DriftGain = 0.5; // 1/s, costante di tempo ~2 s
            const double DirMarginDeg = 8.0;
            const double SmoothDirLimitDeg = 10.0;
            const double RawDirLimitDeg = 50.0;
            const double FlatRawDirLimitDeg = 25.0;
            const double RollRateMin = 3.0; // deg/s
            const double RollVsPitchRatio = 0.5;

            bool rollMotion = Math.Abs(rollRate) >= RollRateMin &&
                              Math.Abs(rollRate) >= RollVsPitchRatio * Math.Abs(p.GyroX);

            if (rollMotion)
            {
                double smoothDir = Math.Atan2(
                    p.SmoothAccX,
                    Math.Sqrt(p.SmoothAccY * p.SmoothAccY + p.SmoothAccZ * p.SmoothAccZ)) * 180.0 / Math.PI;
                double rawDir = Math.Atan2(
                    p.AccX,
                    Math.Sqrt(p.AccY * p.AccY + p.AccZ * p.AccZ)) * 180.0 / Math.PI;

                bool rollIsOffset = Math.Abs(f.Roll) > Math.Abs(smoothDir) + DirMarginDeg;
                if (rollIsOffset && Math.Abs(smoothDir) < SmoothDirLimitDeg)
                {
                    if (rawG >= LoadMin && rawG <= LoadMax &&
                        Math.Abs(f.Roll) >= 2.0 && Math.Abs(rawDir) < RawDirLimitDeg)
                    {
                        double loadAngle = Math.Acos(Math.Clamp(1.0 / rawG, -1.0, 1.0)) * 180.0 / Math.PI;
                        double target = Math.CopySign(loadAngle, f.Roll);
                        f.Roll += DriftGain * (target - f.Roll) * dt;
                    }
                    else if (rawG >= FlatMin && rawG <= FlatMax &&
                             Math.Abs(rawDir) < FlatRawDirLimitDeg)
                    {
                        f.Roll -= DriftGain * f.Roll * dt;
                    }
                }
            }
        }

        f.Roll = Math.Clamp(f.Roll, -85.0, 85.0);
        p.SmoothRoll = f.Roll;

    }

    private void OnTurnCompleted(object? sender, SkiTurn turn)
    {
        OnNewTurn?.Invoke(this, turn);
    }
    public void setMetrics(HashSet<MonitorMode> metrics)
    {

        _detector.RequestedMetrics.Clear();
        foreach (MonitorMode metric in metrics)
        {

            _detector.RequestedMetrics.Add(metric);
        }
    }

    public void SetCalibration(CalibrationOffsets? leftOffsets, CalibrationOffsets? rightOffsets)
    {
        if(leftOffsets != null && rightOffsets != null)
        {
            _leftOffsets = leftOffsets;
            _rightOffsets = rightOffsets;
            _fL.Attitude.ReferencePending = true;
            _fR.Attitude.ReferencePending = true;
        }
        
    }
    private static double PushAndMedian(Queue<double> buf, double newVal, int size = 5)
    {
        buf.Enqueue(newVal);
        if (buf.Count > size) buf.Dequeue();
        var sorted = buf.OrderBy(x => x).ToList();
        return sorted[sorted.Count / 2];
    }
    private static double PushAndAverage(Queue<double> buf, double newVal, int size = 5)
    {
        buf.Enqueue(newVal);
        if (buf.Count > size) buf.Dequeue();
        return buf.Average();
    }
    public void Reset()
    {
        _detector.Reset();
        _lastTimestampL = 0;
        _lastTimestampR = 0;
        _stableFramesCount = 0;
        _fL.IsInitialized = false;
        _fR.IsInitialized = false;
        _fL.Attitude.Reset();
        _fR.Attitude.Reset();
        _fL.AccXBuf.Clear(); _fL.AccYBuf.Clear(); _fL.AccZBuf.Clear();
        _fR.AccXBuf.Clear(); _fR.AccYBuf.Clear(); _fR.AccZBuf.Clear();
    }

}