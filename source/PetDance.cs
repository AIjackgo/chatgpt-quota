using System;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;

namespace ChatGPTQuota
{
    static partial class PetScene
    {
        public const double DanceSeconds = 7.2;

        static void DanceBody(Transform3DGroup motion, AxisAngleRotation3D turn, ScaleTransform3D height,
            TranslateTransform3D step)
        {
            var roll = new AxisAngleRotation3D(new Vector3D(0, 0, 1), 0);
            motion.Children.Insert(2, new RotateTransform3D(roll, 0, -.85, 0));
            var lift = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 0);
            motion.Children.Insert(0, new RotateTransform3D(lift, 0, -.82, -.25));
            Dance(lift, AxisAngleRotation3D.AngleProperty,
                0, 0, .65, -21, 1.23, -10, 1.85, -25, 2.5, -13, 3.35, -8, 3.85, -20,
                4.45, -3, 4.95, -22, 5.18, -4, 5.47, -22, 5.8, -5, 6.44, 9, 7.2, 0);
            // Two side steps, a windup and turn, then a pair of hops and a bow.
            Dance(step, TranslateTransform3D.OffsetXProperty,
                0, 0, .67, -.24, 1.23, -.13, 1.85, .26, 2.5, .12, 3.15, 0,
                4.4, 0, 4.94, -.14, 5.47, .14, 6.16, 0);
            Dance(step, TranslateTransform3D.OffsetYProperty,
                0, 0, .39, .07, .69, 0, .98, .09, 1.25, 0, 1.61, .12, 1.87, 0,
                2.22, .08, 2.52, 0, 3.36, 0, 3.86, .23, 4.42, 0,
                4.65, 0, 4.94, .28, 5.18, 0, 5.47, .24, 5.76, 0);
            Dance(turn, AxisAngleRotation3D.AngleProperty,
                0, -14, .65, -32, 1.2, 13, 1.84, 31, 2.48, -15, 3.05, -30,
                3.32, -48, 4.37, 365, 4.61, 346, 5.19, 326, 5.71, 366, 6.25, 344, 7.2, 346);
            Dance(roll, AxisAngleRotation3D.AngleProperty,
                0, 0, .66, 10, 1.21, -3, 1.85, -11, 2.49, 4, 3.17, 7,
                3.52, -5, 4.42, 0, 4.95, 8, 5.48, -8, 5.97, 0);
            Dance(height, ScaleTransform3D.ScaleYProperty,
                0, 1, .32, .96, .67, 1.03, 1.25, .98, 1.68, 1.06, 2.5, 1,
                3.34, .88, 3.8, 1.09, 4.42, .93, 4.94, 1.06, 5.19, .93, 5.47, 1.07,
                5.76, .94, 6.12, 1, 6.49, .86, 7.2, 1);
        }

        internal static void MoveDanceBone(string bone, double t, Matrix3D parent, ref Matrix3D local)
        {
            if (t >= DanceSeconds) return;
            double left = Pulse(t, .62, .30) + Pulse(t, 1.48, .32) + Pulse(t, 2.28, .27);
            double right = Pulse(t, 1.01, .31) + Pulse(t, 1.91, .26) + Pulse(t, 2.68, .25);
            double spin = Pulse(t, 3.88, .56);
            double hop = Pulse(t, 4.96, .29) + Pulse(t, 5.49, .29);
            double bow = Pulse(t, 6.53, .66);
            var pitch = new Vector3D(1, 0, 0);
            switch (bone)
            {
                case "FrontUpperLeg_L": RotateInScene(ref local, parent, pitch, -65 * left - 36 * hop - 18 * spin + 12 * bow); break;
                case "FrontUpperLeg_R": RotateInScene(ref local, parent, pitch, -65 * right - 36 * hop - 18 * spin + 12 * bow); break;
                case "FrontLowerLeg_L": RotateInScene(ref local, parent, pitch, -25 * left + 38 * spin + 33 * bow); break;
                case "FrontLowerLeg_R": RotateInScene(ref local, parent, pitch, -25 * right + 38 * spin + 33 * bow); break;
                case "BackUpperLeg_L": RotateInScene(ref local, parent, pitch, 24 * right - 19 * hop); break;
                case "BackUpperLeg_R": RotateInScene(ref local, parent, pitch, 24 * left - 19 * hop); break;
                case "Head":
                    RotateInScene(ref local, parent, pitch, -14 * hop + 24 * bow);
                    RotateInScene(ref local, parent, new Vector3D(0, 0, 1), 15 * (left - right));
                    break;
                case "Tail_1": RotateInScene(ref local, parent, new Vector3D(0, 1, 0), 38 * (right - left) + 26 * spin); break;
            }
        }

        static double Pulse(double time, double middle, double radius)
        {
            double distance = Math.Abs(time - middle) / radius;
            return distance >= 1 ? 0 : .5 * (1 + Math.Cos(Math.PI * distance));
        }

        static void RotateInScene(ref Matrix3D local, Matrix3D parent, Vector3D axis, double degrees)
        {
            if (degrees == 0) return;
            parent.Invert();
            axis = parent.Transform(axis);
            axis.Normalize();
            local.Rotate(new Quaternion(axis, degrees));
        }

        static void Dance(Animatable target, System.Windows.DependencyProperty property, params double[] secondsAndValues)
        {
            var track = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(DanceSeconds) };
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            ease.Freeze();
            for (int i = 0; i < secondsAndValues.Length; i += 2)
                track.KeyFrames.Add(new EasingDoubleKeyFrame(secondsAndValues[i + 1],
                    TimeSpan.FromSeconds(secondsAndValues[i]), ease));
            Timeline.SetDesiredFrameRate(track, 60);
            target.BeginAnimation(property, track);
        }
    }
}
