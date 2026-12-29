using System;
using System.Drawing;
using System.Web.Script.Serialization;

namespace ChatGPTQuota
{
    static class PetWalkTests
    {
        static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            Console.WriteLine("PASS " + name);
        }

        static void Main()
        {
            var json = new JavaScriptSerializer();
            var prefs = json.Deserialize<Preferences>("{\"PetRoaming\":true}");
            Check(prefs.PetRoaming && !prefs.PetFreeWalk, "legacy preferences default to horizontal walking");
            prefs.PetFreeWalk = true;
            Check(json.Deserialize<Preferences>(json.Serialize(prefs)).PetFreeWalk, "free walk preference persists");

            var random = new Random(42);
            var area = new Rectangle(0, 0, 1920, 1040);
            var mouse = new Point(500, 310);
            var cat = new Rectangle(1300, 900, 116, 116);
            cat.Location = PetWalk.Target(cat, area, mouse, 1, false, random);
            Check(cat.Left + cat.Width / 2 == mouse.X && cat.Top == 900, "approach horizontally");
            var stroll = PetWalk.Target(cat, area, mouse, 1, false, random);
            Check(stroll.Y == cat.Top && Math.Abs(stroll.X - cat.Left) >= 48 &&
                Math.Abs(stroll.X - cat.Left) <= 96, "wander near the cursor");
            Check(PetWalk.Target(new Rectangle(stroll, cat.Size), area, mouse, 1, false, random) == cat.Location,
                "return to the cursor after an excursion");
            cat.Location = PetWalk.Target(cat, area, mouse, 1, true, random);
            Check(cat.Top == mouse.Y + 16 && cat.Left + cat.Width / 2 == mouse.X, "free walk below cursor");
            Check(PetWalk.Target(cat, area, new Point(1400, 100), 1, false, random).Y == cat.Top,
                "return to horizontal mode at the current height");

            cat.Location = new Point(442, 20);
            for (int i = 0; i < 3; i++)
                cat.Location = PetWalk.Target(cat, area, mouse, 1, true, random);
            Check(cat.Location == new Point(442, 326), "walk around the pointer from above");
            mouse = new Point(1550, 1038);
            cat.Location = PetWalk.Target(cat, area, mouse, 1, true, random);
            Check(area.Contains(cat) && cat.Right < mouse.X && cat.Bottom == area.Bottom,
                "stay beside the pointer at the bottom edge");

            area = new Rectangle(-2400, -100, 2400, 1440);
            for (int i = 0; i < 10000; i++)
            {
                double scale = 1 + random.Next(5) * .25;
                int size = (int)(116 * scale);
                cat = new Rectangle(random.Next(area.Left, area.Right - size + 1),
                    random.Next(area.Top, area.Bottom - size + 1), size, size);
                mouse = new Point(random.Next(area.Left, area.Right), random.Next(area.Top, area.Bottom));
                bool free = i % 2 == 0;
                var target = PetWalk.Target(cat, area, mouse, scale, free, random);
                if (!area.Contains(new Rectangle(target, cat.Size)) || (!free && target.Y != cat.Top))
                    throw new Exception("Out of bounds or unexpected vertical movement");
                if (cat.Contains(mouse))
                {
                    if (target != cat.Location) throw new Exception("Moved during hover");
                    continue;
                }
                var route = Rectangle.Union(cat, new Rectangle(target, cat.Size));
                if (route.Contains(mouse)) throw new Exception("Path covers the cursor");
            }
            Console.WriteLine("PASS 10000 paths at 100-200% scaling on a negative-coordinate display");
        }
    }
}
