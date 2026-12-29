using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace ChatGPTQuota
{
    enum PetPose { Awake, Sleeping, Waiting, Walking, Dancing }

    static partial class PetScene
    {
        public const double Size = 116;

        public static FrameworkElement Create(PetPose pose, bool animated, bool faceRight)
        {
            bool walking = pose == PetPose.Walking, sleeping = pose == PetPose.Sleeping, dancing = pose == PetPose.Dancing;
            var host = new Grid { Width = Size, Height = Size, Background = Brushes.Transparent };
            var shadow = new RadialGradientBrush(Color.FromArgb(90, 43, 30, 34), Color.FromArgb(0, 43, 30, 34));
            host.Children.Add(new Ellipse { Width = sleeping ? 87 : 78, Height = 13, Margin = new Thickness(0, 0, 0, 10),
                VerticalAlignment = VerticalAlignment.Bottom, Fill = shadow, IsHitTestVisible = false });

            var viewport = new Viewport3D { IsHitTestVisible = false, ClipToBounds = false };
            viewport.Camera = new OrthographicCamera(new Point3D(0, .59, 5.4),
                new Vector3D(0, -.59, -5.4), new Vector3D(0, 1, 0), 2.95);
            var lights = new Model3DGroup();
            lights.Children.Add(new AmbientLight(Color.FromRgb(156, 150, 151)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(233, 220, 202), new Vector3D(.55, -1, -.8)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(118, 141, 188), new Vector3D(-.95, -.42, .6)));
            lights.Freeze();
            viewport.Children.Add(new ModelVisual3D { Content = lights });

            double direction = walking ? (faceRight ? 72 : -72) : sleeping ? -34 : -17;
            var turn = new AxisAngleRotation3D(new Vector3D(0, 1, 0), direction);
            var height = new ScaleTransform3D(1, 1, 1, 0, -.96, 0);
            var step = new TranslateTransform3D();
            var motion = new Transform3DGroup();
            motion.Children.Add(height);
            motion.Children.Add(new RotateTransform3D(turn));
            motion.Children.Add(step);
            var model = PetModel.Create(host, pose, animated);
            var placement = new Transform3DGroup();
            placement.Children.Add(new ScaleTransform3D(3.30, 3.30, 3.30));
            placement.Children.Add(new TranslateTransform3D(0, -.96, .14));
            model.Transform = placement;
            viewport.Children.Add(new ModelVisual3D { Content = model, Transform = motion });
            host.Children.Add(viewport);

            if (animated)
            {
                if (dancing)
                    DanceBody(motion, turn, height, step);
                else if (walking)
                {
                    var intoStride = Turn(direction, 200);
                    intoStride.From = -17;
                    turn.BeginAnimation(AxisAngleRotation3D.AngleProperty, intoStride);
                }
                else if (!sleeping)
                {
                    host.MouseEnter += delegate { turn.BeginAnimation(AxisAngleRotation3D.AngleProperty, Turn(12, 360)); };
                    host.MouseLeave += delegate { turn.BeginAnimation(AxisAngleRotation3D.AngleProperty, Turn(direction, 360)); };
                }
            }
            return host;
        }

        static DoubleAnimation Turn(double angle, int milliseconds)
        {
            return new DoubleAnimation(angle, TimeSpan.FromMilliseconds(milliseconds))
                { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        }
    }
}
