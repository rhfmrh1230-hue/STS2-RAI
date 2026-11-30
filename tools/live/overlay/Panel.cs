using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>One suggested action (or choice), already translated.</summary>
internal sealed class Step {
    public string Kind = "", Name = "", Target = "";
    public int Slot;

    /// <summary>Oracle plan lines look like "카드 NAME → 적1 MONSTER (HP 28)", "포션 NAME", "선택: A, B", "턴 종료".</summary>
    public static Step Parse(string text) {
        if (text == "턴 종료") return new Step { Kind = "턴 종료", Name = "턴 종료" };
        var m = Regex.Match(text, @"^(카드|포션|선택:)\s+(.*?)(?:\s+→\s+(.*))?$");
        if (!m.Success) return new Step { Name = text };
        return new Step { Kind = m.Groups[1].Value.TrimEnd(':'), Name = m.Groups[2].Value, Target = m.Groups[3].Value };
    }
}

/// <summary>The overlay's look: a dark translucent card with a highlighted "next move" and the oracle's turn plan.</summary>
internal sealed class Panel_ {
    public string Context, Status, PlanTitle, PlanNote, Encounter, Outcome;
    public bool Won;
    public Step Now;
    public readonly List<Step> Plan = new List<Step>();
    public readonly List<Step> Choices = new List<Step>();

    public void Clear() {
        Context = Status = PlanTitle = PlanNote = Encounter = Outcome = null; Now = null; Plan.Clear(); Choices.Clear();
    }

    public string Signature() {
        var b = new StringBuilder();
        b.Append(Context).Append('|').Append(Status).Append('|').Append(PlanTitle).Append('|').Append(PlanNote).Append('|')
         .Append(Encounter).Append('|').Append(Outcome);
        foreach (var s in new[] { Now }.Concat(Plan).Concat(Choices))
            if (s != null) b.Append('|').Append(s.Kind).Append(s.Name).Append(s.Target).Append(s.Slot);
        return b.ToString();
    }

    static readonly Color Bg1 = Color.FromArgb(236, 24, 27, 36), Bg2 = Color.FromArgb(236, 13, 15, 21);
    static readonly Color Gold = Color.FromArgb(232, 190, 104), GoldDim = Color.FromArgb(90, 232, 190, 104);
    static readonly Color Ink = Color.FromArgb(244, 241, 234), Muted = Color.FromArgb(150, 156, 170);
    static readonly Color Card = Color.FromArgb(98, 212, 160), Potion = Color.FromArgb(178, 140, 255),
        EndTurn = Color.FromArgb(240, 150, 92), Pick = Color.FromArgb(108, 180, 246), Bad = Color.FromArgb(240, 110, 110);

    static Color KindColor(string kind) {
        return kind == "포션" ? Potion : kind == "턴 종료" ? EndTurn : kind == "카드" ? Card : Pick;
    }

    float k;            // scale
    Graphics g;
    float width, pad;
    static readonly StringFormat Fmt = MakeFormat();
    static StringFormat MakeFormat() {
        var f = (StringFormat)StringFormat.GenericTypographic.Clone();
        f.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        f.Trimming = StringTrimming.EllipsisCharacter;
        return f;
    }

    Font F(float size, bool bold) { return new Font("Malgun Gothic", size * k, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }

    float TextHeight(string s, Font f, float w) { return (float)Math.Ceiling(g.MeasureString(s, f, (int)w, Fmt).Height); }
    float TextWidth(string s, Font f) { return g.MeasureString(s, f, 10000, Fmt).Width; }

    float Text(string s, float size, bool bold, Color color, float x, float y, float w) {
        using (var f = F(size, bold)) using (var br = new SolidBrush(color)) {
            float h = TextHeight(s, f, w);
            g.DrawString(s, f, br, new RectangleF(x, y, w + 2, h + 2), Fmt);
            return h;
        }
    }

    void Right(string s, float size, bool bold, Color color, float right, float y) {
        using (var f = F(size, bold)) using (var br = new SolidBrush(color))
            g.DrawString(s, f, br, new PointF(right - TextWidth(s, f), y), Fmt);
    }

    static GraphicsPath Round(RectangleF r, float radius) {
        var p = new GraphicsPath(); float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    void Fill(RectangleF r, float radius, Color color) {
        using (var p = Round(r, radius)) using (var br = new SolidBrush(color)) g.FillPath(br, p);
    }

    void Stroke(RectangleF r, float radius, Color color, float thickness) {
        using (var p = Round(r, radius)) using (var pen = new Pen(color, thickness)) g.DrawPath(pen, p);
    }

    /// <summary>Small rounded label; returns its width.</summary>
    float Chip(string s, Color color, float x, float y) {
        using (var f = F(11.5f, true)) {
            float w = TextWidth(s, f) + 14 * k, h = 19 * k;
            Fill(new RectangleF(x, y, w, h), 5 * k, Color.FromArgb(46, color));
            using (var br = new SolidBrush(color)) g.DrawString(s, f, br, new PointF(x + 7 * k, y + 2.5f * k), Fmt);
            return w;
        }
    }

    void Divider(float y) {
        var r = new RectangleF(pad, y, width - 2 * pad, Math.Max(1, k));
        using (var br = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y, r.Width + 2, r.Height + 1), Color.Transparent, Color.Transparent, 0f)) {
            br.InterpolationColors = new ColorBlend {
                Colors = new[] { Color.FromArgb(0, Gold), GoldDim, Color.FromArgb(0, Gold) }, Positions = new[] { 0f, .5f, 1f } };
            g.FillRectangle(br, r);
        }
    }

    float Hero(float y) {
        float x = pad, w = width - 2 * pad, inner = x + 16 * k, iw = w - 28 * k;
        var color = KindColor(Now.Kind);
        string target = string.IsNullOrEmpty(Now.Target) ? null : "→  " + Now.Target;
        float nameH, targetH = 0;
        using (var f = F(24, true)) nameH = TextHeight(Now.Name, f, iw);
        if (target != null) using (var f = F(13.5f, false)) targetH = TextHeight(target, f, iw) + 3 * k;
        float h = 12 * k + 19 * k + 7 * k + nameH + targetH + 13 * k;
        var box = new RectangleF(x, y, w, h);
        using (var p = Round(box, 10 * k)) using (var br = new LinearGradientBrush(box, Color.FromArgb(62, color), Color.FromArgb(14, color), 0f)) g.FillPath(br, p);
        Stroke(box, 10 * k, Color.FromArgb(120, color), 1.2f * k);
        Fill(new RectangleF(x + 6 * k, y + 10 * k, 3.5f * k, h - 20 * k), 1.7f * k, color);
        float yy = y + 12 * k;
        if (!string.IsNullOrEmpty(Now.Kind)) Chip(Now.Kind, color, inner, yy);
        if (Now.Slot > 0) Right((Now.Kind == "포션" ? "포션 칸 " : "손패 ") + Now.Slot + "번째", 12, false, Muted, x + w - 12 * k, yy + 2 * k);
        yy += 26 * k;
        Text(Now.Name, 24, true, Ink, inner, yy, iw); yy += nameH + 3 * k;
        if (target != null) Text(target, 13.5f, false, Color.FromArgb(206, 210, 220), inner, yy, iw);
        return y + h;
    }

    float Row(Step s, int number, float y) {
        float x = pad, w = width - 2 * pad, tx = x + 30 * k, tw = w - 32 * k;
        var color = KindColor(s.Kind);
        var circle = new RectangleF(x + 1 * k, y + 1 * k, 19 * k, 19 * k);
        using (var br = new SolidBrush(Color.FromArgb(40, color))) g.FillEllipse(br, circle);
        using (var pen = new Pen(Color.FromArgb(150, color), k)) g.DrawEllipse(pen, circle);
        using (var f = F(11, true)) using (var br = new SolidBrush(color)) {
            string n = number.ToString();
            g.DrawString(n, f, br, new PointF(circle.X + (circle.Width - TextWidth(n, f)) / 2, circle.Y + 2.8f * k), Fmt);
        }
        string name = s.Kind == "포션" || s.Kind == "선택" ? s.Kind + " · " + s.Name : s.Name;
        float h = Text(name, 14.5f, true, s.Kind == "턴 종료" ? Muted : Ink, tx, y + 1.5f * k, tw);
        if (!string.IsNullOrEmpty(s.Target)) h += Text("→ " + s.Target, 12, false, Muted, tx, y + 2.5f * k + h, tw) + k;
        return y + Math.Max(h, 19 * k) + 9 * k;
    }

    float Compose(float maxHeight) {
        float x = pad, w = width - 2 * pad, y = 13 * k;
        // header
        var diamond = new[] { new PointF(x + 5 * k, y + 3 * k), new PointF(x + 10 * k, y + 9 * k), new PointF(x + 5 * k, y + 15 * k), new PointF(x, y + 9 * k) };
        using (var br = new SolidBrush(Gold)) g.FillPolygon(br, diamond);
        Text("RAI 전투 조언", 13, true, Gold, x + 17 * k, y, w);
        if (Context != null) Right(Context, 12.5f, false, Muted, x + w, y + 1 * k);
        y += 25 * k; Divider(y); y += 11 * k;

        if (Now != null) {
            y += Text("지금 할 행동", 12, true, Muted, x, y, w) + 5 * k;
            y = Hero(y) + 12 * k;
        } else if (Status != null) {
            var box = new RectangleF(x, y, w, 40 * k);
            Fill(box, 9 * k, Color.FromArgb(18, 255, 255, 255));
            using (var br = new SolidBrush(Color.FromArgb(170, Gold))) g.FillEllipse(br, x + 14 * k, y + 16.5f * k, 7 * k, 7 * k);
            Text(Status, 14, false, Muted, x + 30 * k, y + 11 * k, w - 36 * k);
            y += 52 * k;
        }

        if (Choices.Count > 0) {
            y += Text("선택 추천", 12, true, Muted, x, y, w) + 7 * k;
            foreach (var c in Choices) {
                if (y > maxHeight - 60 * k) break;
                y += Text(c.Kind, 12, false, Muted, x + 2 * k, y, w) + 2 * k;
                y += Text(c.Name, 17, true, Ink, x + 2 * k, y, w) + 11 * k;
            }
        }

        if (PlanTitle != null || PlanNote != null) {
            Divider(y); y += 11 * k;
            Text(PlanTitle ?? "오라클 계획", 13, true, Gold, x, y, w);
            if (Outcome != null) Right(Outcome, 12.5f, true, Won ? Card : Bad, x + w, y + k);
            y += 21 * k;
            if (Encounter != null) y += Text(Encounter + " · 미래를 아는 계획", 11.5f, false, Muted, x, y, w) + 2 * k;
            y += 7 * k;
            if (PlanNote != null) y += Text(PlanNote, 13, false, Muted, x, y, w) + 6 * k;
            for (int i = 0; i < Plan.Count; i++) {
                if (y > maxHeight - 40 * k) { y += Text("그 밖에 " + (Plan.Count - i) + "개 더", 12, false, Muted, x + 30 * k, y, w) + 4 * k; break; }
                y = Row(Plan[i], i + 1, y);
            }
        }
        return y + 10 * k;
    }

    static void Prepare(Graphics graphics) {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
    }

    public Bitmap Render(float scale, int maxHeight) {
        k = scale; width = 318 * k; pad = 15 * k;
        int shadow = (int)(10 * k);
        int height;
        using (var probe = new Bitmap((int)width, 2400, PixelFormat.Format32bppPArgb))
        using (var pg = Graphics.FromImage(probe)) { Prepare(pg); g = pg; height = (int)Math.Ceiling(Compose(maxHeight)); }
        var bmp = new Bitmap((int)width + 2 * shadow, height + 2 * shadow, PixelFormat.Format32bppPArgb);
        using (var bg = Graphics.FromImage(bmp)) {
            Prepare(bg); g = bg; g.TranslateTransform(shadow, shadow);
            var panel = new RectangleF(0, 0, width, height);
            for (int i = 8; i >= 1; i--)  // soft shadow
                Fill(new RectangleF(-i * k, -i * k + 3 * k, width + 2 * i * k, height + 2 * i * k), (14 + i) * k, Color.FromArgb(7, 0, 0, 0));
            using (var p = Round(panel, 14 * k)) using (var br = new LinearGradientBrush(panel, Bg1, Bg2, 90f)) g.FillPath(br, p);
            Stroke(panel, 14 * k, Color.FromArgb(105, Gold), 1.2f * k);
            Stroke(new RectangleF(3 * k, 3 * k, width - 6 * k, height - 6 * k), 11.5f * k, Color.FromArgb(20, 255, 255, 255), k);
            Compose(maxHeight);
        }
        return bmp;
    }

    /// <summary>--preview DIR: render sample states over a dark game-like backdrop.</summary>
    public static void Preview(string dir) {
        var combat = new Panel_ { Context = "37층 · 3턴", PlanTitle = "오라클 계획 · 3턴", Encounter = "곤충술사", Outcome = "HP 69 → 54", Won = true };
        combat.Now = new Step { Kind = "카드", Name = "별똥별+", Target = "적1 곤충술사 (HP 145)", Slot = 3 };
        foreach (var line in new[] { "카드 별똥별+ → 적1 곤충술사 (HP 145)", "카드 쳐내기", "포션 방어도 포션", "카드 군주의 칼날 → 적1 곤충술사 (HP 133)", "턴 종료" })
            combat.Plan.Add(Step.Parse(line));
        var waiting = new Panel_ { Context = "37층 · 1턴", PlanNote = "오라클 계산 중…" };
        waiting.Now = new Step { Kind = "턴 종료", Name = "턴 종료" };
        var pick = new Panel_ { Context = "8층" };
        pick.Choices.Add(new Step { Kind = "카드 보상", Name = "포격" });
        pick.Choices.Add(new Step { Kind = "다음 칸", Name = "휴식 (열 4)" });
        var idle = new Panel_ { Status = "전투 대기 중" };
        var all = new[] { combat, waiting, pick, idle };
        var shots = all.Select(p => p.Render(1.25f, 900)).ToList();
        using (var canvas = new Bitmap(shots.Sum(s => s.Width) + 20 * (shots.Count + 1), shots.Max(s => s.Height) + 40))
        using (var cg = Graphics.FromImage(canvas)) {
            using (var br = new LinearGradientBrush(new Rectangle(0, 0, canvas.Width, canvas.Height), Color.FromArgb(70, 92, 96), Color.FromArgb(54, 38, 52), 35f))
                cg.FillRectangle(br, 0, 0, canvas.Width, canvas.Height);
            int x = 20;
            foreach (var s in shots) { cg.DrawImage(s, x, 20, s.Width, s.Height); x += s.Width + 20; s.Dispose(); }
            canvas.Save(System.IO.Path.Combine(dir, "preview.png"), ImageFormat.Png);
        }
    }
}
