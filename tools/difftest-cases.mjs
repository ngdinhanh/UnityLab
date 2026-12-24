// Bộ ca cho thử vi sai (difftest.mjs). Mỗi ca: namespace riêng DiffTest.<Tên>, file trong Assets/__DiffTest.
//   line: dòng của bảng đối chiếu với Hot Reload (reports/parity-progress.md)
//   files: bản đầu; edits: bản sửa (chuỗi, hoặc hàm nhận bản đầu)
//   setup: eval chạy trước khi vá (và lại sau biên dịch đủ): đăng ký delegate, tạo object...
//   probe: eval đo kết quả (trả chuỗi)
//   wantHot: false nếu ca này phải biên dịch đủ
//   diffOk: regex: được phép khác biên dịch đủ CHỈ KHI kết quả vá có lưu ý khớp regex này (cảnh báo rõ, như yêu cầu)
//   play: 'during' | 'after', frames
//   hotCheck / hotExpect: eval chạy ngay sau bản vá (chỉ lượt vá nóng), kết quả phải khớp regex (Inspector thấy field mới...)
const ns = (name, body) => `// difftest (deleted after the run)\nusing System;\nusing System.Collections.Generic;\nnamespace DiffTest.${name}\n{\n${body}\n}\n`;

export const CASES = [
  {
    name: 'LambdaRegistered', line: 1,
    files: {
      'LambdaRegistered.cs': ns('LambdaRegistered', `
    public static class Hub
    {
        public static Action<int> OnHit;
        public static Func<int> Stored;
        public static List<Func<int, int>> List = new List<Func<int, int>>();
        public static Host H;
        public static UnityEngine.Events.UnityEvent Ev = new UnityEngine.Events.UnityEvent();
        public static Func<int> Nested;
        public static int evCount;
    }
    public class Host
    {
        int bonus = 5;
        int count;
        public void Setup()
        {
            int local = 10;
            Hub.OnHit += x => count += x + bonus;
            Hub.Stored = () => local + count;
            Hub.List.Add(x => x * 2);
            Func<int, int> lf = Local;
            Hub.List.Add(lf);
            Hub.Ev.AddListener(() => Hub.evCount += 1);
            for (int i = 0; i < 1; i++)
            {
                int inner = 7;
                Hub.Nested = () => inner + local + bonus;
            }
            int Local(int y) => y + local;
        }
        public string Probe()
        {
            Hub.OnHit(1);
            Hub.Ev.Invoke();
            return count + "|" + Hub.Stored() + "|" + Hub.List[0](3) + "|" + Hub.List[1](4) + "|" + Hub.evCount + "|" + Hub.Nested();
        }
    }`),
    },
    edits: {
      'LambdaRegistered.cs': (t) => t
        .replace('Hub.OnHit += x => count += x + bonus;', 'Hub.OnHit += x => count += x * 100 + bonus;')
        .replace('Hub.Stored = () => local + count;', 'Hub.Stored = () => local * 2 + count;')
        .replace('Hub.List.Add(x => x * 2);', 'Hub.List.Add(x => x * 3);')
        .replace('Hub.Ev.AddListener(() => Hub.evCount += 1);', 'Hub.Ev.AddListener(() => Hub.evCount += 10);')
        .replace('Hub.Nested = () => inner + local + bonus;', 'Hub.Nested = () => inner * 1000 + local + bonus;')
        .replace('int Local(int y) => y + local;', 'int Local(int y) => y + local + 1000;'),
    },
    setup: 'DiffTest.LambdaRegistered.Hub.H = new DiffTest.LambdaRegistered.Host(); DiffTest.LambdaRegistered.Hub.H.Setup(); return 1;',
    probe: 'DiffTest.LambdaRegistered.Hub.H.Probe()',
  },
  {
    name: 'LambdaFieldInit', line: 1,
    files: {
      'LambdaFieldInit.cs': ns('LambdaFieldInit', `
    public static class Keep { public static Thing T; }
    public class Thing
    {
        public int k = 3;
        public Func<int> F = () => 1;
        public Func<int> G;
        public Thing() { G = () => k + 1; }
    }`),
    },
    edits: { 'LambdaFieldInit.cs': (t) => t.replace('public Func<int> F = () => 1;', 'public Func<int> F = () => 2;').replace('G = () => k + 1;', 'G = () => k + 100;') },
    setup: 'DiffTest.LambdaFieldInit.Keep.T = new DiffTest.LambdaFieldInit.Thing(); return 1;',
    probe: 'DiffTest.LambdaFieldInit.Keep.T.F() + "|" + DiffTest.LambdaFieldInit.Keep.T.G()',
  },
  {
    // lambda mới bắt thêm biến mà closure cũ không có: không vá thẳng được -> delegate cũ chạy code cũ, kết quả PHẢI có lưu ý rõ
    name: 'LambdaNewCapture', line: 1,
    files: {
      'LambdaNewCapture.cs': ns('LambdaNewCapture', `
    public static class Hub { public static Func<int> F; }
    public class Host
    {
        public void Setup() { int a = 1; int b = 2; Hub.F = () => a; b++; }
    }`),
    },
    edits: { 'LambdaNewCapture.cs': (t) => t.replace('Hub.F = () => a;', 'Hub.F = () => a + b;') },
    setup: 'new DiffTest.LambdaNewCapture.Host().Setup(); return 1;',
    probe: 'DiffTest.LambdaNewCapture.Hub.F().ToString()',
    diffOk: /OLD lambda/,
  },
  {
    // lambda mới chèn TRƯỚC lambda cũ (số thứ tự của trình biên dịch lệch), tham số bắt giữ, hàm static, async, lồng nhau, struct, discard
    name: 'LambdaShapes', line: 1,
    files: {
      'LambdaShapes.cs': ns('LambdaShapes', `
    public static class Hub
    {
        public static List<Func<int>> Fs = new List<Func<int>>();
        public static Func<int, int> P;
        public static Func<System.Threading.Tasks.Task<int>> A;
        public static Func<Func<int>> Outer;
        public static Func<int> Inner;
        public static Func<int, int, int> D;
        public static int log;
    }
    public struct S { public int v; public void Reg(int k) { int z = k; Hub.Fs.Add(() => z + 1); } }
    public class Host
    {
        public int n = 3;
        public static void Static(int p) { Hub.P = x => x + p; }
        public void Setup()
        {
            Hub.Fs.Add(() => n);
            Static(4);
            Hub.A = async () => { await System.Threading.Tasks.Task.CompletedTask; return n + 1; };
            Hub.Outer = () => { int q = 2; Hub.Inner = () => q + n; return Hub.Inner; };
            Hub.Outer();
            new S().Reg(5);
            Hub.D = (_, _) => 1;
        }
        public static string Probe()
        {
            var a = Hub.A().Result;
            return string.Join(",", Hub.Fs.ConvertAll(f => f())) + "|" + Hub.P(1) + "|" + a + "|" + Hub.Inner() + "|" + Hub.D(1, 2);
        }
    }`),
    },
    edits: {
      'LambdaShapes.cs': (t) => t
        .replace('Hub.Fs.Add(() => n);', 'Hub.log = new List<int> { 1, 2 }.Find(v => v > 1); Hub.Fs.Add(() => n * 10);')
        .replace('Hub.P = x => x + p;', 'Hub.P = x => x + p * 100;')
        .replace('return n + 1; };', 'return n + 1000; };')
        .replace('Hub.Inner = () => q + n;', 'Hub.Inner = () => q * 50 + n;')
        .replace('Hub.Fs.Add(() => z + 1);', 'Hub.Fs.Add(() => z + 7);')
        .replace('Hub.D = (_, _) => 1;', 'Hub.D = (_, _) => 2;'),
    },
    setup: 'new DiffTest.LambdaShapes.Host().Setup(); return 1;',
    probe: 'DiffTest.LambdaShapes.Host.Probe()',
  },
  {
    // vá ở Edit mode rồi vào Play: vòng đời mới (Awake / OnEnable / Start / Update / OnDisable / OnDestroy) theo enabled, SetActive, Destroy
    name: 'MsgLifecycle', line: 2, play: 'after',
    files: {
      'MsgLife.cs': ns('MsgLifecycle', `
    public class MsgLife : UnityEngine.MonoBehaviour
    {
        public static Dictionary<string, List<string>> Log = new Dictionary<string, List<string>>();
        void Note(string what) { if (!Log.TryGetValue(name, out var l)) Log[name] = l = new List<string>(); l.Add(what); }
        public static string Dump() { var ks = new List<string>(Log.Keys); ks.Sort(); return string.Join(";", ks.ConvertAll(k => k + ":" + string.Join(",", Log[k]))); }
    }`),
    },
    edits: {
      'MsgLife.cs': (t) => t.replace('public static string Dump()', 'void Awake() { Note("A"); } void OnEnable() { Note("E"); } void Start() { Note("S"); } void OnDisable() { Note("D"); } ' +
        'void OnDestroy() { Note("X"); } bool up; void Update() { if (!up) { up = true; Note("U"); } } bool late; void LateUpdate() { if (!late) { late = true; Note("L"); } }\n        public static string Dump()'),
    },
    setup: [
      'DiffTest.MsgLifecycle.MsgLife.Log.Clear(); return 1;',
      // DontDestroyOnLoad: game tự nạp scene khác lúc boot (large project) thì object thử không bị hủy giữa chừng (thời điểm khác nhau mỗi lượt)
      'var a = new GameObject("a"); Object.DontDestroyOnLoad(a); a.AddComponent<DiffTest.MsgLifecycle.MsgLife>(); var b = new GameObject("b"); Object.DontDestroyOnLoad(b); b.AddComponent<DiffTest.MsgLifecycle.MsgLife>(); ' +
        'var c = new GameObject("c"); Object.DontDestroyOnLoad(c); c.SetActive(false); c.AddComponent<DiffTest.MsgLifecycle.MsgLife>(); return 1;',
      400,
      'GameObject.Find("b").GetComponent<DiffTest.MsgLifecycle.MsgLife>().enabled = false; ' +
        'foreach (var g in Resources.FindObjectsOfTypeAll<GameObject>()) if (g.name == "c" && g.scene.IsValid()) g.SetActive(true); return 1;',
      400,
      'Object.Destroy(GameObject.Find("a")); GameObject.Find("b").GetComponent<DiffTest.MsgLifecycle.MsgLife>().enabled = true; return 1;',
      400,
    ],
    probe: 'DiffTest.MsgLifecycle.MsgLife.Dump()',
  },
  {
    // trigger / va chạm 3D và 2D thêm lúc đang Play, vật thể tạo sau khi vá, cả component đang tắt (Unity vẫn gửi message va chạm cho nó)
    name: 'MsgPhysics', line: 2, play: 'during',
    files: {
      'MsgPhys.cs': ns('MsgPhysics', `
    public class MsgPhys : UnityEngine.MonoBehaviour
    {
        public static List<string> Log = new List<string>();
        public static string Dump() { var l = new List<string>(Log); l.Sort(); return string.Join(",", l); }
    }`),
    },
    edits: {
      'MsgPhys.cs': (t) => t.replace('public static string Dump()', 'void OnTriggerEnter(UnityEngine.Collider o) { Log.Add(name + ">t>" + o.name); } ' +
        'void OnCollisionEnter(UnityEngine.Collision c) { Log.Add(name + ">c>" + c.gameObject.name); } ' +
        'void OnTriggerEnter2D(UnityEngine.Collider2D o) { Log.Add(name + ">t2>" + o.name); }\n        public static string Dump()'),
    },
    setup: 'DiffTest.MsgPhysics.MsgPhys.Log.Clear(); return 1;',
    after: [
      'var t = new GameObject("trig"); t.AddComponent<BoxCollider>().isTrigger = true; t.AddComponent<DiffTest.MsgPhysics.MsgPhys>(); ' +
        'var off = new GameObject("trigoff"); off.transform.position = new Vector3(10, 0, 0); off.AddComponent<BoxCollider>().isTrigger = true; off.AddComponent<DiffTest.MsgPhysics.MsgPhys>().enabled = false; ' +
        'var t2 = new GameObject("trig2d"); t2.transform.position = new Vector3(20, 0, 0); t2.AddComponent<BoxCollider2D>().isTrigger = true; t2.AddComponent<DiffTest.MsgPhysics.MsgPhys>(); ' +
        'var floor = new GameObject("floor"); floor.transform.position = new Vector3(30, 0, 0); floor.AddComponent<BoxCollider>(); floor.AddComponent<DiffTest.MsgPhysics.MsgPhys>(); return 1;',
      200,
      'foreach (var x in new[] { 0f, 10f }) { var b = new GameObject("ball" + x); b.transform.position = new Vector3(x, 0, 0); b.AddComponent<SphereCollider>(); b.AddComponent<Rigidbody>().useGravity = false; } ' +
        'var b2 = new GameObject("ball2d"); b2.transform.position = new Vector3(20, 0, 0); b2.AddComponent<CircleCollider2D>(); b2.AddComponent<Rigidbody2D>().gravityScale = 0; ' +
        'var drop = new GameObject("drop"); drop.transform.position = new Vector3(30, 3, 0); drop.AddComponent<BoxCollider>(); drop.AddComponent<Rigidbody>(); return 1;',
      1500,
    ],
    probe: 'DiffTest.MsgPhysics.MsgPhys.Dump()',
  },
  {
    // vá ở Edit mode, vào Play CÓ nạp lại domain (bản vá áp lại lúc nạp): message mới chạy; Instantiate bản sao lúc Play
    name: 'MsgFreshPlay', line: 2, play: 'after', fresh: true,
    files: {
      'MsgFresh.cs': ns('MsgFreshPlay', `
    public class MsgFresh : UnityEngine.MonoBehaviour
    {
        public static List<string> Log = new List<string>();
        public static string Dump() { var l = new List<string>(Log); l.Sort(); return string.Join(",", l); }
    }`),
    },
    edits: {
      'MsgFresh.cs': (t) => t.replace('public static string Dump()', 'void Awake() { Log.Add("A:" + name); } bool once; void FixedUpdate() { if (!once) { once = true; Log.Add("F:" + name); } } ' +
        'void OnTransformParentChanged() { Log.Add("P:" + name); }\n        public static string Dump()'),
    },
    setup: [
      'DiffTest.MsgFreshPlay.MsgFresh.Log.Clear(); var a = new GameObject("orig"); a.AddComponent<DiffTest.MsgFreshPlay.MsgFresh>(); return 1;',
      300,
      'var c = Object.Instantiate(GameObject.Find("orig")); c.name = "clone"; return 1;',
      300,
      'GameObject.Find("clone").transform.SetParent(GameObject.Find("orig").transform); return 1;',
      300,
    ],
    probe: 'DiffTest.MsgFreshPlay.MsgFresh.Dump()',
  },
  {
    // như Hot Reload: OnValidate (chạy ở Edit mode) và message của ScriptableObject thì biên dịch đủ
    name: 'MsgRefused', line: 2, wantHot: false,
    files: {
      'MsgRefused.cs': ns('MsgRefused', `
    public class MsgVal : UnityEngine.MonoBehaviour { public int v; }
    public class MsgSo : UnityEngine.ScriptableObject { public int v; }`),
    },
    edits: {
      'MsgRefused.cs': (t) => t.replace('public class MsgVal : UnityEngine.MonoBehaviour { public int v; }', 'public class MsgVal : UnityEngine.MonoBehaviour { public int v; void OnValidate() { v = 1; } }')
        .replace('public class MsgSo : UnityEngine.ScriptableObject { public int v; }', 'public class MsgSo : UnityEngine.ScriptableObject { public int v; void OnEnable() { v = 2; } }'),
    },
    probe: 'ScriptableObject.CreateInstance<DiffTest.MsgRefused.MsgSo>().v.ToString()',
  },
  {
    // áp một phần lúc đang Play: hàm sửa thường vá ngay; đổi kiểu field serialize (không vá được) chờ biên dịch đủ, có lý do
    name: 'PartialPlay', line: 3, play: 'during', wantPartial: true,
    files: {
      'PartialPlay.cs': ns('PartialPlay', `
    public static class PartA { public static int V() { return 1; } }
    public class PartB : UnityEngine.MonoBehaviour { public int keep = 5; public int Get() => keep; }`),
    },
    edits: { 'PartialPlay.cs': (t) => t.replace('public static int V() { return 1; }', 'public static int V() { return 2; }').replace('public int keep = 5;', 'public float keep = 5;').replace('public int Get() => keep;', 'public int Get() => (int)keep;') },
    setup: 'return 1;',
    probe: 'DiffTest.PartialPlay.PartA.V().ToString()',
  },
  {
    // áp một phần ở Edit mode: thêm class mới chưa vá được (attribute) + sửa hàm khác cùng file: hàm vá ngay, phần kia biên dịch đủ nền
    name: 'PartialEdit', line: 3, wantPartial: true,
    files: {
      'PartialEdit.cs': ns('PartialEdit', `
    public static class PartC { public static int V() { return 10; } }
    public class PartD { public virtual int W() { return 1; } }`),
    },
    edits: { 'PartialEdit.cs': (t) => t.replace('return 10;', 'return 20;').replace('public virtual int W() { return 1; }', 'public virtual int W() { return 1; } public virtual int X() { return 3; }') },
    probe: 'DiffTest.PartialEdit.PartC.V() + "|" + new DiffTest.PartialEdit.PartD().X()',
  },
  {
    // biên dịch đủ lúc Play, restartPlay: dừng Play, biên dịch, vào Play lại; kết quả báo rõ trạng thái game mất
    name: 'PlayRestart', line: 12, play: 'during', wantHot: false, wantRestart: true, compile: { restartPlay: true },
    files: {
      'PlayRestart.cs': ns('PlayRestart', `
    public class PR : UnityEngine.MonoBehaviour { public int keep = 5; public static int V() { return 1; } }`),
    },
    edits: { 'PlayRestart.cs': (t) => t.replace('public int keep = 5;', 'public float keep = 5;').replace('return 1;', 'return 2;') },
    setup: 'return 1;',
    probe: 'Application.isPlaying + " " + DiffTest.PlayRestart.PR.V()',
  },
  {
    // const đổi giá trị: mọi chỗ dùng ở file khác (cả const tính từ nó, case của switch, giá trị mặc định tính từ nó) chạy giá trị mới
    name: 'ConstChange', line: 6,
    files: {
      'ConstCfg.cs': ns('ConstChange', `
    public static class Cfg { public const int Max = 3; public const int Twice = Max * 2; public const string Tag = "a"; }`),
      'ConstUse.cs': ns('ConstChange', `
    public static class UseCfg
    {
        public static int Get() => Cfg.Max + Cfg.Twice;
        public static string T() => Cfg.Tag + "!";
        public static int Sw(int x) { switch (x) { case Cfg.Max: return 1; default: return 0; } }
        public static int Def(int v = Cfg.Max) => v;
        public static int CallDef() => Def();
        public static System.Func<int> L => () => Cfg.Max * 10;
    }`),
    },
    edits: { 'ConstCfg.cs': (t) => t.replace('Max = 3', 'Max = 4').replace('Tag = "a"', 'Tag = "b"') },
    probe: 'DiffTest.ConstChange.UseCfg.Get() + "|" + DiffTest.ConstChange.UseCfg.T() + "|" + DiffTest.ConstChange.UseCfg.Sw(4) + "|" + DiffTest.ConstChange.UseCfg.CallDef() + "|" + DiffTest.ConstChange.UseCfg.L()',
  },
  {
    // enum đổi giá trị (B = 5 -> 7, C ngầm định theo sau) và thêm thành viên D, dùng ở file khác, không đọc tên: vá chỗ dùng
    name: 'EnumChange', line: 6,
    files: {
      'EnumDef.cs': ns('EnumChange', `
    public enum Kind { A, B = 5, C }`),
      'EnumUse.cs': ns('EnumChange', `
    public static class UseKind
    {
        public static int Code(Kind k) { switch (k) { case Kind.B: return 100; case Kind.C: return 200; default: return (int)k; } }
        public static int Sum() => (int)Kind.B + (int)Kind.C + Code(Kind.C) + Code((Kind)8);
    }`),
    },
    edits: { 'EnumDef.cs': (t) => t.replace('B = 5, C', 'B = 7, C, D'), 'EnumUse.cs': (t) => t.replace('+ Code((Kind)8);', '+ Code((Kind)8) + (int)Kind.D;') },
    probe: 'DiffTest.EnumChange.UseKind.Sum().ToString()',
  },
  {
    // enum đổi giá trị mà có chỗ in tên (ToString / nối chuỗi): vá chỗ dùng không đủ (metadata cũ) -> biên dịch đủ, như vậy mới đúng
    name: 'EnumObserved', line: 6, wantHot: false,
    files: {
      'EnumObs.cs': ns('EnumObserved', `
    public enum Mode { Off, On = 2 }
    public static class UseMode { public static string Show() => Mode.On + ":" + (int)Mode.On; }`),
    },
    edits: { 'EnumObs.cs': (t) => t.replace('On = 2', 'On = 3') },
    probe: 'DiffTest.EnumObserved.UseMode.Show()',
  },
  {
    // giá trị mặc định của tham số đổi: chỗ gọi bỏ trống đối số (file khác, constructor, cả object initializer) dùng giá trị mới
    name: 'DefaultParam', line: 6,
    files: {
      'DefDecl.cs': ns('DefaultParam', `
    public class Shop { public int fee; public Shop(int fee = 1) { this.fee = fee; } public static int Price(int baseCost, int tax = 3, string unit = "g") => baseCost + tax + unit.Length; }`),
      'DefUse.cs': ns('DefaultParam', `
    public static class Buy { public static string Run() => Shop.Price(10) + "|" + Shop.Price(10, 1) + "|" + new Shop().fee; }`),
    },
    edits: { 'DefDecl.cs': (t) => t.replace('int tax = 3, string unit = "g"', 'int tax = 7, string unit = "kg"').replace('int fee = 1', 'int fee = 9') },
    probe: 'DiffTest.DefaultParam.Buy.Run()',
  },
  {
    // const dùng trong attribute (đọc qua reflection): biên dịch đủ, chỉ rõ chỗ
    name: 'ConstAttribute', line: 6, wantHot: false,
    files: {
      'ConstAttr.cs': ns('ConstAttribute', `
    public static class K { public const string Name = "x"; }
    [System.ComponentModel.Description(K.Name)] public class Tagged { }
    public static class Read { public static string Get() => ((System.ComponentModel.DescriptionAttribute)System.Attribute.GetCustomAttribute(typeof(Tagged), typeof(System.ComponentModel.DescriptionAttribute))).Description; }`),
    },
    edits: { 'ConstAttr.cs': (t) => t.replace('Name = "x"', 'Name = "y"') },
    probe: 'DiffTest.ConstAttribute.Read.Get()',
  },
  {
    // partial class trải 2 file: sửa thân hàm dùng thành viên phần kia, thêm hàm mới và field mới ở một phần, sửa constructor / khởi tạo field
    name: 'PartialClass', line: 5,
    files: {
      'PartA.cs': ns('PartialClass', `
    public partial class Unit
    {
        public int hp = 10;
        public int Hit(int d) { hp -= Scale(d); return hp; }
    }`),
      'PartB.cs': ns('PartialClass', `
    public partial class Unit
    {
        int armor = 1;
        int Scale(int d) => d - armor;
        public Unit() { armor = 2; }
    }
    public static class UseUnit { public static string Run() { var u = new Unit(); return u.Hit(5) + "|" + u.Hit(3); } }`),
    },
    edits: {
      'PartA.cs': (t) => t.replace('hp -= Scale(d); return hp;', 'hp -= Scale(d) * 2 + Bonus(); crit++; return hp * 10 + crit;')
        .replace('public int hp = 10;', 'public int hp = 10;\n        int crit;\n        int Bonus() => armor + 1;'),
      'PartB.cs': (t) => t.replace('int Scale(int d) => d - armor;', 'int Scale(int d) => d - armor * 2;'),
    },
    probe: 'DiffTest.PartialClass.UseUnit.Run()',
  },
  {
    // partial struct + constructor của struct (gán this), đổi khởi tạo; hàm thay đổi this của struct
    name: 'StructCtor', line: 5,
    files: {
      'StructCtor.cs': ns('StructCtor', `
    public partial struct Vec
    {
        public int x, y;
        public Vec(int a) { x = a; y = a + 1; }
        public void Grow() { x += 1; }
    }
    public partial struct Vec { public int Sum() => x + y; }
    public static class UseVec { public static string Run() { var v = new Vec(2); v.Grow(); return v.Sum() + "|" + v.x; } }`),
    },
    edits: { 'StructCtor.cs': (t) => t.replace('x = a; y = a + 1;', 'x = a * 10; y = a + 5;').replace('x += 1;', 'x += 100; y *= 2;') },
    probe: 'DiffTest.StructCtor.UseVec.Run()',
  },
  {
    // record: sửa thân hàm, sửa thân constructor -> vá; thêm property (đổi Equals / ToString sinh ra) -> biên dịch đủ cho kiểu đó
    name: 'RecordEdit', line: 5,
    files: {
      'RecordEdit.cs': ns('RecordEdit', `
    public record Item(string Name, int Count)
    {
        public int Total() => Count * 2;
        public string Label => Name + Count;
    }
    public static class UseItem { public static string Run() { var i = new Item("a", 3); return i.Total() + "|" + i.Label + "|" + i; } }`) + 'namespace System.Runtime.CompilerServices { internal static class IsExternalInit { } }\n', // Unity chưa có sẵn kiểu này (record cần)
    },
    edits: { 'RecordEdit.cs': (t) => t.replace('Count * 2', 'Count * 7').replace('Name + Count', 'Name + "#" + Count') },
    probe: 'DiffTest.RecordEdit.UseItem.Run()',
  },
  {
    name: 'RecordShape', line: 5, wantHot: false,
    files: {
      'RecordShape.cs': ns('RecordShape', `
    public record Pt(int X) { }
    public static class UsePt { public static string Run() => new Pt(1).ToString(); }`),
    },
    edits: { 'RecordShape.cs': (t) => t.replace('public record Pt(int X) { }', 'public record Pt(int X) { public int Y { get; init; } = 4; }') },
    probe: 'DiffTest.RecordShape.UsePt.Run()',
  },
  {
    // kiểu lồng mới trong kiểu cũ (class + struct + enum), dùng từ hàm đã có
    name: 'NestedNew', line: 5, wantPartial: true,
    files: {
      'NestedNew.cs': ns('NestedNew', `
    public class Outer
    {
        int seed = 3;
        public string Run() => seed.ToString();
        public int Other() => 1;
    }`),
    },
    edits: {
      'NestedNew.cs': (t) => t.replace('Other() => 1;', 'Other() => 2;').replace('public string Run() => seed.ToString();', `class Inner { public int v; public Inner(int v) { this.v = v; } public int Twice() => v * 2; }
        struct Pair { public int a, b; }
        enum Tone { Low, High = 4 }
        public string Run() { var i = new Inner(seed); var p = new Pair { a = 1, b = i.Twice() }; return p.a + p.b + "|" + (int)Tone.High + "|" + Tone.High; }`),
    },
    probe: 'new DiffTest.NestedNew.Outer().Run() + "|" + new DiffTest.NestedNew.Outer().Other()',
  },
  {
    // partial: constructor ở một phần, khởi tạo field ở phần khác CÙNG file: constructor thay thế chạy đủ khởi tạo theo thứ tự
    name: 'PartialCtor', line: 5,
    files: {
      'PartialCtor.cs': ns('PartialCtor', `
    public partial class Box { public int a = 1; public Box() { a += 10; } }
    public partial class Box { public int b = 2; public string Show() => a + "|" + b; }
    public static class UseBox { public static string Run() => new Box().Show(); }`),
    },
    edits: { 'PartialCtor.cs': (t) => t.replace('a += 10;', 'a += 20 + b;').replace('public int b = 2;', 'public int b = 5;') },
    probe: 'DiffTest.PartialCtor.UseBox.Run()',
  },
  {
    // partial ở 2 file, sửa khởi tạo field mà phần kia có constructor: thứ tự khởi tạo giữa các file do trình biên dịch chọn -> kiểu này
    // biên dịch đủ, phần còn lại vá ngay
    name: 'PartialCtorSplit', line: 5, wantPartial: true,
    files: {
      'SplitA.cs': ns('PartialCtorSplit', `
    public partial class Pack { public int n = 1; }
    public static class Other { public static int V() => 1; }`),
      'SplitB.cs': ns('PartialCtorSplit', `
    public partial class Pack { public Pack() { n *= 3; } }
    public static class UsePack { public static string Run() => new Pack().n + "|" + Other.V(); }`),
    },
    edits: { 'SplitA.cs': (t) => t.replace('n = 1;', 'n = 4;').replace('V() => 1;', 'V() => 2;') },
    probe: 'DiffTest.PartialCtorSplit.UsePack.Run()',
  },
  {
    // sửa thân operator, chuyển kiểu, indexer (get / set, cả dạng =>), event add / remove tự viết: vá như hàm thường
    name: 'MemberKindsEdit', line: 7,
    files: {
      'MemberKindsEdit.cs': ns('MemberKindsEdit', `
    public struct Money
    {
        public int v;
        public Money(int v) { this.v = v; }
        public static Money operator +(Money a, Money b) => new Money(a.v + b.v);
        public static bool operator ==(Money a, Money b) => a.v == b.v;
        public static bool operator !=(Money a, Money b) => a.v != b.v;
        public override bool Equals(object o) => o is Money m && m.v == v;
        public override int GetHashCode() => v;
        public static implicit operator int(Money m) => m.v;
        public static explicit operator Money(string s) => new Money(s.Length);
    }
    public class Bag
    {
        int[] items = new int[4];
        public int this[int i] { get => items[i]; set => items[i] = value; }
        public string this[string k] => k + items[0];
        System.Action handlers;
        public int adds;
        public event System.Action Changed { add { handlers += value; adds++; } remove { handlers -= value; } }
        public void Fire() => handlers?.Invoke();
    }
    public static class UseKinds
    {
        public static string Run()
        {
            var m = new Money(2) + new Money(3);
            int asInt = m;
            var b = new Bag(); b[1] = 7; int hit = 0;
            b.Changed += () => hit++; b.Fire();
            return asInt + "|" + (m == new Money(5)) + "|" + ((Money)"abc").v + "|" + b[1] + "|" + b["k"] + "|" + b.adds + "|" + hit;
        }
    }`),
    },
    edits: {
      'MemberKindsEdit.cs': (t) => t.replace('new Money(a.v + b.v)', 'new Money(a.v + b.v * 10)').replace('=> a.v == b.v;', '=> a.v == b.v || a.v == 32;')
        .replace('implicit operator int(Money m) => m.v;', 'implicit operator int(Money m) => m.v + 1000;').replace('new Money(s.Length)', 'new Money(s.Length * 3)')
        .replace('get => items[i]; set => items[i] = value;', 'get => items[i] * 2; set => items[i] = value + 1;').replace('=> k + items[0];', '=> k + "!" + items[0];')
        .replace('handlers += value; adds++;', 'handlers += value; handlers += value; adds += 5;'),
    },
    probe: 'DiffTest.MemberKindsEdit.UseKinds.Run()',
  },
  {
    // thêm operator, chuyển kiểu tường minh, indexer, event add / remove tự viết; dùng trong hàm đã sửa
    name: 'MemberKindsNew', line: 7,
    files: {
      'MemberKindsNew.cs': ns('MemberKindsNew', `
    public class Vec2
    {
        public int x, y;
        public Vec2(int x, int y) { this.x = x; this.y = y; }
    }
    public class Grid
    {
        public int[] cells = new int[3];
        public System.Action ev;
    }
    public static class UseNew { public static string Run() => "0"; }`),
    },
    edits: {
      'MemberKindsNew.cs': (t) => t.replace('public Vec2(int x, int y) { this.x = x; this.y = y; }', `public Vec2(int x, int y) { this.x = x; this.y = y; }
        public static Vec2 operator *(Vec2 a, int k) => new Vec2(a.x * k, a.y * k);
        public static Vec2 operator -(Vec2 a) => new Vec2(-a.x, -a.y);
        public static explicit operator int(Vec2 a) => a.x + a.y;`)
        .replace('public System.Action ev;', `public System.Action ev;
        public int this[int i] { get => cells[i] + 100; set => cells[i] = value * 2; }
        public int subs;
        public event System.Action OnTick { add { ev += value; subs++; } remove { ev -= value; subs--; } }`)
        .replace('public static string Run() => "0";', `public static string Run()
        {
            var v = -(new Vec2(1, 2) * 3);
            var g = new Grid(); g[1] = 5; int ticks = 0;
            System.Action a = () => ticks += 10;
            g.OnTick += a; g.OnTick += () => ticks++; g.ev(); g.OnTick -= a; g.ev();
            return v.x + "|" + v.y + "|" + (int)v + "|" + g[1] + "|" + g.cells[1] + "|" + g.subs + "|" + ticks;
        }`),
    },
    probe: 'DiffTest.MemberKindsNew.UseNew.Run()',
  },
  {
    // operator == mới: code chưa sửa đang so tham chiếu sẽ gọi nó sau biên dịch đủ -> biên dịch đủ
    name: 'NewEquality', line: 7, wantHot: false,
    files: {
      'NewEquality.cs': ns('NewEquality', `
    public class Key { public int id; public Key(int id) { this.id = id; } }
    public static class Cmp { public static string Run() => (new Key(1) == new Key(1)).ToString(); }`),
    },
    edits: { 'NewEquality.cs': (t) => t.replace('public Key(int id) { this.id = id; }', 'public Key(int id) { this.id = id; }\n        public static bool operator ==(Key a, Key b) => a?.id == b?.id;\n        public static bool operator !=(Key a, Key b) => !(a == b);\n        public override bool Equals(object o) => o is Key k && k.id == id;\n        public override int GetHashCode() => id;') },
    probe: 'DiffTest.NewEquality.Cmp.Run()',
  },
  {
    // đổi quyền truy cập (private -> public hàm có sửa thân, field private -> internal, property, constructor): vá, không cần biên dịch đủ
    name: 'AccessChange', line: 7,
    files: {
      'AccessChange.cs': ns('AccessChange', `
    public class Acc
    {
        int hidden = 4;
        int Calc(int a) => a + hidden;
        int Prop { get; set; } = 2;
        Acc() { }
        public static Acc Make() => new Acc();
        public string Run() => Calc(1) + "|" + Prop;
    }`),
    },
    edits: { 'AccessChange.cs': (t) => t.replace('    int hidden = 4;', '    internal int hidden = 4;').replace('    int Calc(int a) => a + hidden;', '    public int Calc(int a) => a * 10 + hidden;')
      .replace('    int Prop { get; set; } = 2;', '    public int Prop { get; private set; } = 2;').replace('    Acc() { }', '    internal Acc() { }') },
    probe: 'DiffTest.AccessChange.Acc.Make().Run()',
  },
  {
    // đổi quyền truy cập của hàm có overload: chỗ gọi chưa sửa có thể chọn overload khác -> biên dịch đủ
    name: 'AccessOverload', line: 7, wantHot: false,
    files: {
      'AccessOverload.cs': ns('AccessOverload', `
    public class Base { public string F(object o) => "obj"; }
    public class Derived : Base { string F(int i) => "int"; }
    public static class UseOv { public static string Run() => new Derived().F(1); }`),
    },
    edits: { 'AccessOverload.cs': (t) => t.replace('string F(int i) => "int";', 'public string F(int i) => "int";') },
    probe: 'DiffTest.AccessOverload.UseOv.Run()',
  },
  {
    // thêm hàm virtual mới vào kiểu đã nạp: vtable cố định -> biên dịch đủ (Hot Reload cũng vậy)
    name: 'NewVirtual', line: 7, wantHot: false,
    files: {
      'NewVirtual.cs': ns('NewVirtual', `
    public class Animal { public string Name() => "a"; }
    public class Dog : Animal { }
    public static class UseAnimal { public static string Run() => new Dog().Name(); }`),
    },
    edits: { 'NewVirtual.cs': (t) => t.replace('public string Name() => "a"; }', 'public string Name() => "a" + Sound(); public virtual string Sound() => "..."; }').replace('public class Dog : Animal { }', 'public class Dog : Animal { public override string Sound() => "woof"; }') },
    probe: 'DiffTest.NewVirtual.UseAnimal.Run()',
  },
  {
    // thêm interface vào class đã nạp: bảng interface cố định -> biên dịch đủ (Hot Reload cũng vậy)
    name: 'NewInterface', line: 7, wantHot: false,
    files: {
      'NewInterface.cs': ns('NewInterface', `
    public interface IHas { int Get(); }
    public class Thing { public int Get() => 3; }
    public static class UseThing { public static string Run() => (new Thing() is IHas).ToString(); }`),
    },
    edits: { 'NewInterface.cs': (t) => t.replace('public class Thing {', 'public class Thing : IHas {') },
    probe: 'DiffTest.NewInterface.UseThing.Run()',
  },
  {
    // sửa thân cài đặt interface tường minh (hàm, property, event add / remove), gọi qua interface
    name: 'ExplicitImpl', line: 7,
    files: {
      'ExplicitImpl.cs': ns('ExplicitImpl', `
    public interface IShape { int Area(); int Sides { get; } }
    public class Sq : IShape
    {
        int IShape.Area() => 4;
        int IShape.Sides => 4;
    }
    public static class UseShape { public static string Run() { IShape s = new Sq(); return s.Area() + "|" + s.Sides; } }`),
    },
    edits: { 'ExplicitImpl.cs': (t) => t.replace('int IShape.Area() => 4;', 'int IShape.Area() => 16;').replace('int IShape.Sides => 4;', 'int IShape.Sides => 40;') },
    probe: 'DiffTest.ExplicitImpl.UseShape.Run()',
  },
  {
    // đổi tên field (không serialize): object có sẵn giữ giá trị cũ ở tên mới
    name: 'FieldRename', line: 8,
    files: {
      'FieldRename.cs': ns('FieldRename', `
    public class Counter { int count; public void Add(int n) { count += n; } public int Get() => count; }
    public static class Keep { public static Counter C; }`),
    },
    edits: { 'FieldRename.cs': (t) => t.replace('int count; public void Add(int n) { count += n; } public int Get() => count;', 'int total; public void Add(int n) { total += n; } public int Get() => total * 10;') },
    setup: 'DiffTest.FieldRename.Keep.C = new DiffTest.FieldRename.Counter(); DiffTest.FieldRename.Keep.C.Add(5); return 1;',
    probe: 'DiffTest.FieldRename.Keep.C.Get().ToString()',
  },
  {
    // field serialize đổi tên kèm [FormerlySerializedAs]: Unity chuyển dữ liệu; vá nóng giữ giá trị, field mới hiện trong Inspector
    name: 'FieldRenameSerialized', line: 8,
    files: {
      'HotRenamed.cs': ns('FieldRenameSerialized', `
    public class HotRenamed : UnityEngine.MonoBehaviour { public int speed = 1; public void Init() { speed = 7; } public string Show() => speed.ToString(); }
    public static class Keep { public static HotRenamed R; }`),
    },
    edits: { 'HotRenamed.cs': (t) => t.replace('public int speed = 1; public void Init() { speed = 7; } public string Show() => speed.ToString();', '[UnityEngine.Serialization.FormerlySerializedAs("speed")] public int velocity = 1; public void Init() { velocity = 7; } public string Show() => "v" + velocity;') },
    setup: 'var go = new UnityEngine.GameObject("difftest-renamed"); DiffTest.FieldRenameSerialized.Keep.R = go.AddComponent<DiffTest.FieldRenameSerialized.HotRenamed>(); DiffTest.FieldRenameSerialized.Keep.R.Init(); return 1;',
    probe: 'DiffTest.FieldRenameSerialized.Keep.R.Show()',
    hotCheck: 'string.Join(",", UnityLab.HotInspector.Describe(DiffTest.FieldRenameSerialized.Keep.R))', hotExpect: /^velocity=7$/,
  },
  {
    // field serialize mới: Inspector đọc / ghi được (cùng giá trị code thấy), Instantiate chép giá trị sang bản sao như Unity chép field serialize
    name: 'FieldInspectorClone', line: 8, play: 'during',
    files: {
      'HotSpawnee.cs': ns('FieldInspectorClone', `
    public class HotSpawnee : UnityEngine.MonoBehaviour { public int hp = 1; }
    public static class SpawnUse
    {
        public static string Run()
        {
            var src = new UnityEngine.GameObject("difftest-src");
            var c = src.AddComponent<HotSpawnee>(); c.hp = 3;
            var clone = UnityEngine.Object.Instantiate(src);
            var cc = clone.GetComponent<HotSpawnee>();
            var r = cc.hp.ToString();
            UnityEngine.Object.DestroyImmediate(clone); UnityEngine.Object.DestroyImmediate(src);
            return r;
        }
    }`),
    },
    edits: { 'HotSpawnee.cs': (t) => t.replace('public int hp = 1; }', 'public int hp = 1; public int armor = 2; [UnityEngine.SerializeField] float speed = 1.5f; public float Speed => speed; }')
      .replace('c.hp = 3;', 'c.hp = 3; c.armor = 9;').replace('var r = cc.hp.ToString();', 'var r = cc.hp + "|" + cc.armor + "|" + cc.Speed;') },
    probe: 'DiffTest.FieldInspectorClone.SpawnUse.Run()',
    hotCheck: 'var go = new UnityEngine.GameObject("difftest-insp"); var h = go.AddComponent<DiffTest.FieldInspectorClone.HotSpawnee>(); var d = string.Join(",", UnityLab.HotInspector.Describe(h)); UnityEngine.Object.DestroyImmediate(go); return d;', hotExpect: /^armor=2,speed=1[.,]5$/,
  },
  {
    // dòng 14: hàm bị IL weaver / ILPostProcessor dệt (ở đây một ILPostProcessor thử bằng Mono.Cecil chèn lời gọi hàm nó sinh ra, như
    // Netcode / Mirror): vá nóng sẽ mất phần dệt -> hàm đó biên dịch đủ (lý do rõ), hàm không bị dệt cùng kiểu vẫn vá ngay
    name: 'WovenIL', line: 14, wantPartial: true, requires: 'com.unity.nuget.mono-cecil',
    files: {
      'WeaveCodeGen/Unity.UnityLabWeaveTest.CodeGen.asmdef': "{\n  \"name\": \"Unity.UnityLabWeaveTest.CodeGen\",\n  \"rootNamespace\": \"\",\n  \"references\": [],\n  \"includePlatforms\": [\n    \"Editor\"\n  ],\n  \"excludePlatforms\": [],\n  \"allowUnsafeCode\": false,\n  \"overrideReferences\": true,\n  \"precompiledReferences\": [\n    \"Mono.Cecil.dll\",\n    \"Mono.Cecil.Rocks.dll\",\n    \"Mono.Cecil.Pdb.dll\",\n    \"Mono.Cecil.Mdb.dll\"\n  ],\n  \"autoReferenced\": false,\n  \"defineConstraints\": [],\n  \"versionDefines\": [],\n  \"noEngineReferences\": false\n}",
      'WeaveCodeGen/Weaver.cs': "// difftest (deleted after the run): ILPostProcessor thử, dệt hàm có [WeaveMe] như Netcode / Mirror (thêm hàm mới, chèn lời gọi)\nusing System.IO;\nusing System.Linq;\nusing Mono.Cecil;\nusing Mono.Cecil.Cil;\nusing Unity.CompilationPipeline.Common.ILPostProcessing;\n\nnamespace UnityLabWeaveTest\n{\n    public class Weaver : ILPostProcessor\n    {\n        public override ILPostProcessor GetInstance() => this;\n        static DefaultAssemblyResolver Resolver(ICompiledAssembly a)\n        {\n            var r = new DefaultAssemblyResolver();\n            foreach (var d in a.References.Select(Path.GetDirectoryName).Distinct()) r.AddSearchDirectory(d);\n            return r;\n        }\n        public override bool WillProcess(ICompiledAssembly a) => a.Name == \"Assembly-CSharp\";\n        public override ILPostProcessResult Process(ICompiledAssembly a)\n        {\n            if (!WillProcess(a)) return null;\n            var rp = new ReaderParameters { ReadSymbols = true, SymbolStream = new MemoryStream(a.InMemoryAssembly.PdbData), SymbolReaderProvider = new PortablePdbReaderProvider(), ReadingMode = ReadingMode.Immediate, AssemblyResolver = Resolver(a) };\n            var asm = AssemblyDefinition.ReadAssembly(new MemoryStream(a.InMemoryAssembly.PeData), rp);\n            var mod = asm.MainModule;\n            bool changed = false;\n            foreach (var t in mod.GetTypes().ToList())\n                foreach (var m in t.Methods.ToList())\n                {\n                    if (!m.HasBody || !m.CustomAttributes.Any(c => c.AttributeType.Name == \"WeaveMeAttribute\")) continue;\n                    var f = new FieldDefinition(\"__woven_hits_\" + m.Name, FieldAttributes.Public | FieldAttributes.Static, mod.TypeSystem.Int32);\n                    t.Fields.Add(f);\n                    var h = new MethodDefinition(\"__woven_hit_\" + m.Name, MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Void);\n                    var hp = h.Body.GetILProcessor();\n                    hp.Emit(OpCodes.Ldsfld, f); hp.Emit(OpCodes.Ldc_I4_1); hp.Emit(OpCodes.Add); hp.Emit(OpCodes.Stsfld, f); hp.Emit(OpCodes.Ret);\n                    t.Methods.Add(h);\n                    var p = m.Body.GetILProcessor();\n                    p.InsertBefore(m.Body.Instructions[0], p.Create(OpCodes.Call, h));\n                    changed = true;\n                }\n            if (!changed) return null;\n            var pe = new MemoryStream();\n            var pdb = new MemoryStream();\n            asm.Write(pe, new WriterParameters { SymbolWriterProvider = new PortablePdbWriterProvider(), SymbolStream = pdb, WriteSymbols = true });\n            return new ILPostProcessResult(new InMemoryAssembly(pe.ToArray(), pdb.ToArray()));\n        }\n    }\n}\n",
      'WovenIL.cs': ns('WovenIL', `
    public class WeaveMeAttribute : System.Attribute { }
    public static class Woven
    {
        [WeaveMe] public static int Score(int x) => x + 1;
        public static int Plain(int x) => x * 2;
        public static string Run() => Score(1) + "|" + Plain(2) + "|" + (typeof(Woven).GetField("__woven_hits_Score") != null);
    }`),
    },
    edits: { 'WovenIL.cs': (t) => t.replace('=> x + 1;', '=> x + 100;').replace('=> x * 2;', '=> x * 20;') },
    setup: 'DiffTest.WovenIL.Woven.Run(); return 1;',
    probe: 'DiffTest.WovenIL.Woven.Run()',
  },
  {
    // dòng 9: đổi khởi tạo static (đã chạy) -> biên dịch đủ cho riêng nó (Hot Reload vá mà không chạy lại: im lặng sai); phần khác vá ngay
    name: 'StaticInit', line: 9, wantPartial: true,
    files: {
      'StaticInit.cs': ns('StaticInit', `
    public static class Tables
    {
        public static int[] Costs = { 1, 2, 3 };
        public static readonly string Name = "a";
        static int fromCctor;
        static Tables() { fromCctor = 5; }
        public static string Run() => Costs[1] + "|" + Name + "|" + fromCctor + "|" + Other();
        static int Other() => 1;
    }`),
    },
    edits: { 'StaticInit.cs': (t) => t.replace('{ 1, 2, 3 }', '{ 1, 20, 3 }').replace('Name = "a"', 'Name = "b"').replace('fromCctor = 5;', 'fromCctor = 50;').replace('Other() => 1;', 'Other() => 2;') },
    probe: 'DiffTest.StaticInit.Tables.Run()',
  },
  {
    // đổi khởi tạo field / auto-property static (đã chạy) của kiểu KHÔNG có static constructor (như Rap FeverBoostBarView.LookRest: struct
    // lồng private, static readonly): khởi tạo lại bằng giá trị mới ở bảng phụ, mọi chỗ dùng chưa sửa (cả khởi tạo field instance) đọc giá trị mới
    name: 'StaticReinit', line: 9, play: 'during',
    files: {
      'StaticReinit.cs': ns('StaticReinit', `
    public class Bar
    {
        private struct Look { public float Amp, Speed; public Look(float a, float s) { Amp = a; Speed = s; } }
        private static readonly Look LookRest = new Look(0.003f, 0.25f);
        public static readonly string Name = "a";
        static int[] Costs = { 1, 2, 3 };
        public static int Count { get; set; } = 7;
        private Look m_Look = LookRest;
        public static Bar Keep;
        public static string Run() => LookRest.Amp + "|" + LookRest.Speed + "|" + Name + "|" + Costs[1] + "|" + Count + "|" + new Bar().m_Look.Speed;
    }`),
    },
    edits: { 'StaticReinit.cs': (t) => t.replace('new Look(0.003f, 0.25f)', 'new Look(0.006f, 0.5f)').replace('Name = "a"', 'Name = "b"').replace('{ 1, 2, 3 }', '{ 1, 20, 3 }').replace('{ get; set; } = 7;', '{ get; set; } = 70;') },
    setup: 'DiffTest.StaticReinit.Bar.Keep = new DiffTest.StaticReinit.Bar(); return DiffTest.StaticReinit.Bar.Run();',
    probe: 'DiffTest.StaticReinit.Bar.Run()',
    wantNote: /re-initialized with the new value/,
  },
  {
    // Hot Reload #319: const -> static readonly (chỗ dùng đã chép giá trị const): phải đúng (ở đây biên dịch đủ)
    name: 'ConstToReadonly', line: 15, wantHot: false,
    files: {
      'ConstRo.cs': ns('ConstToReadonly', `
    public static class Lim { public const int Max = 3; }
    public static class UseLim { public static int Get() => Lim.Max * 2; }`),
    },
    edits: { 'ConstRo.cs': (t) => t.replace('public const int Max = 3;', 'public static readonly int Max = 4;') },
    probe: 'DiffTest.ConstToReadonly.UseLim.Get().ToString()',
  },
  {
    // Hot Reload báo "đã vá" hàm generic mà không áp: ở đây hoặc chạy đúng hoặc biên dịch đủ (difftest so kết quả)
    name: 'GenericEdit', line: 15, wantHot: false,
    files: {
      'GenericEdit.cs': ns('GenericEdit', `
    public static class Pick
    {
        public static T First<T>(T a, T b) => a;
        public static string Run() => First(1, 2) + "|" + First("x", "y") + "|" + First(1.5f, 2.5f);
    }
    public class Box<T> { public T v; public T Get() => v; }
    public static class UseBox { public static string Run() => new Box<int> { v = 3 }.Get() + "|" + new Box<string> { v = "s" }.Get(); }`),
    },
    edits: { 'GenericEdit.cs': (t) => t.replace('First<T>(T a, T b) => a;', 'First<T>(T a, T b) => b;').replace('public T Get() => v;', 'public T Get() => default(T) == null ? v : v;') },
    probe: 'DiffTest.GenericEdit.Pick.Run() + "|" + DiffTest.GenericEdit.UseBox.Run()',
  },
  {
    // struct private lồng (cả struct máy trạng thái viết tay như mã dịch ngược): hàm instance và constructor vá được (this đi dạng ref byte)
    name: 'HiddenStruct', line: 5,
    files: {
      'HiddenStruct.cs': ns('HiddenStruct', `
    public class Host
    {
        struct Acc { public int n; public Acc(int s) { n = s; } public void Add(int k) { n += k; } public int Get() => n; }
        public static string Run() { var a = new Acc(1); a.Add(2); a.Add(3); return a.Get().ToString(); }
    }`),
    },
    edits: { 'HiddenStruct.cs': (t) => t.replace('n = s;', 'n = s * 100;').replace('n += k;', 'n += k * 10;') },
    probe: 'DiffTest.HiddenStruct.Host.Run()',
  },
  {
    // hàm mới gọi qua ?. trong câu lệnh (Rap: OpenPanel<P>(...)?.FocusProduct(d)): vá được; receiver null thì không gọi
    name: 'NewMethodCond', line: 7,
    files: {
      'NewMethodCond.cs': ns('NewMethodCond', `
    public class Panel { public int hits; public static Panel Open(bool ok) => ok ? new Panel() : null; }
    public static class UsePanel { public static string Run() { var p = Panel.Open(true); Panel.Open(false); return p.hits.ToString(); } }`),
    },
    edits: { 'NewMethodCond.cs': (t) => t.replace('public int hits;', 'public int hits; public void Focus(int k) { hits += k; }')
      .replace('var p = Panel.Open(true); Panel.Open(false);', 'var p = Panel.Open(true); p?.Focus(5); Panel.Open(false)?.Focus(7);') },
    probe: 'DiffTest.NewMethodCond.UsePanel.Run()',
  },
  {
    // đổi chữ ký / xóa hàm / thêm overload ở assembly A trong khi chỗ gọi nằm ở assembly B (asmdef riêng, không sửa): vá lại cả hàm gọi ở B,
    // rồi vào Play (domain reload -> Reapply với ACaller đứng trước ZCore theo bảng chữ cái)
    name: 'SigCrossAsm', line: 6, play: 'after',
    files: {
      'SigCrossZCore/UnityLab.DiffTest.ZCore.asmdef': '{\n  "name": "UnityLab.DiffTest.ZCore",\n  "autoReferenced": true\n}\n',
      'SigCrossZCore/CoreLib.cs': ns('SigCrossAsm', `
    public class BaseSvc { public virtual string Tag() => "base"; }
    public class SubSvc : BaseSvc { public new string Tag() => "sub"; }
    public class CoreSvc
    {
        public static int Lines(int n) => n * 2;
        public int Calc(int x) => x + 1;
        public static string Pick(object v) => "obj:" + v;
    }`),
      'SigCrossACaller/UnityLab.DiffTest.ACaller.asmdef': '{\n  "name": "UnityLab.DiffTest.ACaller",\n  "references": ["UnityLab.DiffTest.ZCore"],\n  "autoReferenced": true\n}\n',
      'SigCrossACaller/CallerSuite.cs': ns('SigCrossAsm', `
    public static class CallerSuite
    {
        public static string Run()
        {
            var s = new CoreSvc();
            return CoreSvc.Lines(5) + "|" + s.Calc(4) + "|" + CoreSvc.Pick(9) + "|" + CoreSvc.Pick("s") + "|" + new SubSvc().Tag();
        }
    }`),
    },
    edits: {
      'SigCrossZCore/CoreLib.cs': (t) => t
        .replace('public new string Tag() => "sub"; ', '')
        .replace('public static int Lines(int n) => n * 2;', 'public static int Lines(int n, int extra = 7) => n * 2 + extra;')
        .replace('public int Calc(int x) => x + 1;', 'public int Calc(int x, int mul = 3) => (x + 1) * mul;')
        .replace('public static string Pick(object v) => "obj:" + v;', 'public static string Pick(object v) => "obj:" + v;\n        public static string Pick(int v) => "int:" + (v * 10);'),
    },
    probe: 'DiffTest.SigCrossAsm.CallerSuite.Run()',
  },
  {
    // chỗ gọi ở assembly khác nằm trong khởi tạo static (đã chạy, không vá lại được) -> biên dịch đủ kèm lý do
    name: 'SigCrossAsmUnsafe', line: 6, wantHot: false,
    files: {
      'SigUnsafeCore/UnityLab.DiffTest.UnsafeCore.asmdef': '{\n  "name": "UnityLab.DiffTest.UnsafeCore",\n  "autoReferenced": true\n}\n',
      'SigUnsafeCore/UnsafeCore.cs': ns('SigCrossAsmUnsafe', `
    public static class UCore { public static int Seed(int x) => x + 1; }`),
      'SigUnsafeCaller/UnityLab.DiffTest.UnsafeCaller.asmdef': '{\n  "name": "UnityLab.DiffTest.UnsafeCaller",\n  "references": ["UnityLab.DiffTest.UnsafeCore"],\n  "autoReferenced": true\n}\n',
      'SigUnsafeCaller/UnsafeCaller.cs': ns('SigCrossAsmUnsafe', `
    public static class UCaller { public static readonly int Cached = UCore.Seed(5); public static int Run() => Cached; }`),
    },
    edits: {
      'SigUnsafeCore/UnsafeCore.cs': (t) => t.replace('Seed(int x) => x + 1;', 'Seed(int x, int k = 10) => x + k;'),
    },
    probe: 'DiffTest.SigCrossAsmUnsafe.UCaller.Run().ToString()',
  },

  // ==================== Dòng 17: Đổi khai báo hàm / property (giữ tham số), field class generic, modifier kiểu ====================

  // --- Việc 1: Đổi khai báo hàm không ảo / property có thân (15 ca) ---
  {
    // 1.1 void Foo() -> bool Foo(): chỗ gọi chưa sửa bỏ qua giá trị trả về, chỗ gọi đã sửa đọc bool
    name: 'DeclRetVoidToBool', line: 17,
    wantNote: /return type of TryActivate changed.*re-patched/i,
    files: {
      'DeclRetVoidBool.cs': ns('DeclRetVoidToBool', `
    public class Gate
    {
        public int count;
        public void TryActivate() { count += 1; }
    }
    public static class UneditedCaller
    {
        public static int Fire(Gate g) { g.TryActivate(); return g.count; }
    }
    public static class EditedCaller
    {
        public static string Run()
        {
            var g = new Gate();
            int a = UneditedCaller.Fire(g);
            g.TryActivate();
            return a + "|" + g.count;
        }
    }`),
    },
    edits: {
      'DeclRetVoidBool.cs': (t) => t
        .replace('public void TryActivate() { count += 1; }', 'public bool TryActivate() { count += 10; return count >= 20; }')
        .replace('g.TryActivate();\n            return a + "|" + g.count;', 'bool ok = g.TryActivate();\n            return a + "|" + g.count + "|" + ok;'),
    },
    probe: 'DiffTest.DeclRetVoidToBool.EditedCaller.Run()',
  },
  {
    // 1.2 int -> float: chỗ gọi CHƯA sửa ở file khác dùng chuyển kiểu ngầm (double / float) và var
    name: 'DeclRetIntToFloat', line: 17,
    wantNote: /return type of Calc changed \(int -> float\)/i,
    files: {
      'DeclRetIntFloatA.cs': ns('DeclRetIntToFloat', `
    public class Pricer
    {
        public int Calc(int qty) => qty * 2;
    }`),
      'DeclRetIntFloatB.cs': ns('DeclRetIntToFloat', `
    public static class PricerUse
    {
        public static string Run()
        {
            var p = new Pricer();
            double d = p.Calc(3);
            float f = p.Calc(2);
            var v = p.Calc(5);
            return d.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|"
                 + f.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|"
                 + v.GetType().Name + ":" + v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }`),
    },
    edits: {
      'DeclRetIntFloatA.cs': (t) => t.replace('public int Calc(int qty) => qty * 2;', 'public float Calc(int qty) => qty * 2.5f;'),
    },
    probe: 'DiffTest.DeclRetIntToFloat.PricerUse.Run()',
  },
  {
    // 1.3 void -> IEnumerator chạy qua StartCoroutine(Foo()) thật trong Play mode
    name: 'DeclRetToCoroutine', line: 17, play: 'during', frames: 4,
    files: {
      'CoroHost.cs': ns('DeclRetToCoroutine', `
    public class CoroHost : UnityEngine.MonoBehaviour
    {
        public string log = "";
        public void Step() { log += "sync;"; }
        public void Trigger() { Step(); }
    }
    public static class CoroHub { public static CoroHost H; }`),
    },
    setup: 'var go = new UnityEngine.GameObject("DeclRetCoro"); DiffTest.DeclRetToCoroutine.CoroHub.H = go.AddComponent<DiffTest.DeclRetToCoroutine.CoroHost>(); return 1;',
    edits: {
      'CoroHost.cs': (t) => t
        .replace('public void Step() { log += "sync;"; }', 'public System.Collections.IEnumerator Step() { log += "a;"; yield return null; log += "b;"; }')
        .replace('public void Trigger() { Step(); }', 'public void Trigger() { StartCoroutine(Step()); }'),
    },
    after: 'DiffTest.DeclRetToCoroutine.CoroHub.H.Trigger(); return 1;',
    probe: 'DiffTest.DeclRetToCoroutine.CoroHub.H.log',
  },
  {
    // 1.4 int -> async Task<int>: hàm đồng bộ đổi thành async trả Task<int>
    name: 'DeclRetToTaskAsync', line: 17,
    files: {
      'DeclRetTask.cs': ns('DeclRetToTaskAsync', `
    using System.Threading.Tasks;
    public class Loader
    {
        public int Fetch(int seed) => seed + 1;
        public static string Run()
        {
            var l = new Loader();
            return l.Fetch(5).ToString();
        }
    }`),
    },
    edits: {
      'DeclRetTask.cs': (t) => t
        .replace('public int Fetch(int seed) => seed + 1;', 'public async Task<int> Fetch(int seed) { await Task.CompletedTask; return seed * 10 + 3; }')
        .replace('return l.Fetch(5).ToString();', 'return l.Fetch(5).GetAwaiter().GetResult().ToString();'),
    },
    probe: 'DiffTest.DeclRetToTaskAsync.Loader.Run()',
  },
  {
    // 1.5 Thêm / bỏ async khi giữ nguyên kiểu trả về Task<int>: detour tại chỗ, cả delegate tạo trước bản vá cũng chạy code mới
    name: 'DeclAsyncToggleInPlace', line: 17,
    files: {
      'DeclAsyncInPlace.cs': ns('DeclAsyncToggleInPlace', `
    using System.Threading.Tasks;
    public class Pipe
    {
        public static Func<int, Task<int>> PreDel;
        public Task<int> Forward(int x) => Task.FromResult(x + 1);
        public async Task<int> Backward(int x) { await Task.CompletedTask; return x + 2; }
        public static string Run()
        {
            var p = new Pipe();
            int a = PreDel(4).GetAwaiter().GetResult();
            int b = p.Forward(6).GetAwaiter().GetResult();
            int c = p.Backward(6).GetAwaiter().GetResult();
            return a + "|" + b + "|" + c;
        }
    }`),
    },
    setup: 'var p = new DiffTest.DeclAsyncToggleInPlace.Pipe(); DiffTest.DeclAsyncToggleInPlace.Pipe.PreDel = p.Forward; return 1;',
    edits: {
      'DeclAsyncInPlace.cs': (t) => t
        .replace('public Task<int> Forward(int x) => Task.FromResult(x + 1);', 'public async Task<int> Forward(int x) { await Task.CompletedTask; return x * 10; }')
        .replace('public async Task<int> Backward(int x) { await Task.CompletedTask; return x + 2; }', 'public Task<int> Backward(int x) => Task.FromResult(x * 100);'),
    },
    probe: 'DiffTest.DeclAsyncToggleInPlace.Pipe.Run()',
  },
  {
    // 1.6 State machine async / iterator đang chạy dở trước lúc vá giữ code cũ; lần gọi mới sau bản vá chạy code mới
    name: 'DeclAsyncInFlightKeepsOld', line: 17,
    files: {
      'DeclInFlight.cs': ns('DeclAsyncInFlightKeepsOld', `
    using System.Collections;
    using System.Threading.Tasks;
    public static class FlowHub
    {
        public static TaskCompletionSource<int> InFlightGate;
        public static TaskCompletionSource<int> NextGate;
        public static Task<string> InFlightTask;
        public static IEnumerator InFlightIter;
        public static FlowWorker InFlightWorker;
    }
    public class FlowWorker
    {
        public string log = "";
        public async Task<string> WaitStep()
        {
            var g = FlowHub.NextGate ?? FlowHub.InFlightGate;
            int v = await g.Task.ConfigureAwait(false);
            return "old:" + v;
        }
        public IEnumerator Walk()
        {
            log += "1;";
            yield return null;
            log += "old2;";
        }
        public static string FreshProbe()
        {
            var w = new FlowWorker();
            var g = new TaskCompletionSource<int>();
            g.TrySetResult(9);
            FlowHub.NextGate = g;
            string r1 = w.WaitStep().GetAwaiter().GetResult();
            var it = w.Walk();
            while (it.MoveNext()) { }
            return r1 + "|" + w.log;
        }
    }`),
    },
    setup: 'var w = new DiffTest.DeclAsyncInFlightKeepsOld.FlowWorker(); DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightWorker = w; DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightGate = new System.Threading.Tasks.TaskCompletionSource<int>(); DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.NextGate = null; DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightTask = w.WaitStep(); DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightIter = w.Walk(); DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightIter.MoveNext(); return 1;',
    edits: {
      'DeclInFlight.cs': (t) => t
        .replace('public async Task<string> WaitStep()\n        {\n            var g = FlowHub.NextGate ?? FlowHub.InFlightGate;\n            int v = await g.Task.ConfigureAwait(false);\n            return "old:" + v;\n        }',
                 'public Task<string> WaitStep() => Task.FromResult("new:9");')
        .replace('public IEnumerator Walk()', 'internal IEnumerator Walk()')
        .replace('log += "old2;";', 'log += "new2;";'),
    },
    hotCheck: 'DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightGate.TrySetResult(5); DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightIter.MoveNext(); return DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightTask.GetAwaiter().GetResult() + "|" + DiffTest.DeclAsyncInFlightKeepsOld.FlowHub.InFlightWorker.log;',
    hotExpect: /^old:5\|1;old2;$/,
    probe: 'DiffTest.DeclAsyncInFlightKeepsOld.FlowWorker.FreshProbe()',
  },
  {
    // 1.7 Đổi kiểu trả về không thunk được (object -> string) khi hàm cũ đã / đang dùng làm method group (delegate): biên dịch đủ kèm lý do
    name: 'DeclMethodGroupAndOldDelegate', line: 17, wantHot: false,
    wantReason: /method group|delegate/i,
    files: {
      'DeclMethodGroup.cs': ns('DeclMethodGroupAndOldDelegate', `
    public static class MgHub
    {
        public static Func<object> PreSaved;
        public static string log = "";
    }
    public class Speaker
    {
        public object Tag() => "oldObj";
        public static object StaticTag() => "oldStatic";
        public Func<object> SelfGroup() => this.Tag;
    }
    public static class UneditedWire
    {
        public static string InvokeFresh()
        {
            var s = new Speaker();
            Func<object> a = s.Tag;
            Func<object> b = Speaker.StaticTag;
            Func<object> c = s.SelfGroup();
            return a() + "|" + b() + "|" + c();
        }
    }`),
    },
    setup: 'var s = new DiffTest.DeclMethodGroupAndOldDelegate.Speaker(); DiffTest.DeclMethodGroupAndOldDelegate.MgHub.PreSaved = s.Tag; return 1;',
    edits: {
      'DeclMethodGroup.cs': (t) => t
        .replace('public object Tag() => "oldObj";', 'public string Tag() => "newStr";')
        .replace('public static object StaticTag() => "oldStatic";', 'public static string StaticTag() => "newStaticStr";'),
    },
    probe: 'DiffTest.DeclMethodGroupAndOldDelegate.MgHub.PreSaved() + "|" + DiffTest.DeclMethodGroupAndOldDelegate.UneditedWire.InvokeFresh()',
  },
  {
    // 1.8 Thêm / bỏ static: chỗ gọi chưa sửa trong cùng lớp (Mul(3), Bonus()) được vá lại, thân mới dùng được field instance / this
    name: 'DeclStaticToggle', line: 17,
    wantNote: /(added static to Mul|removed static from Bonus)/i,
    files: {
      'DeclStaticToggle.cs': ns('DeclStaticToggle', `
    public class MathBox
    {
        public int scale = 4;
        public int Mul(int x) => x * 2;
        public static int Bonus() => 5;
        public string UneditedCaller() => Mul(3) + "|" + Bonus();
        public static string Run() => new MathBox().UneditedCaller();
    }`),
    },
    edits: {
      'DeclStaticToggle.cs': (t) => t
        .replace('public int Mul(int x) => x * 2;', 'public static int Mul(int x) => x * 10;')
        .replace('public static int Bonus() => 5;', 'public int Bonus() => this.scale * 7;')
        .replace('public static string Run() => new MathBox().UneditedCaller();', 'public static string Run() => MathBox.Mul(2) + "|" + new MathBox().UneditedCaller();'),
    },
    probe: 'DiffTest.DeclStaticToggle.MathBox.Run()',
  },
  {
    // 1.9 Thêm / bỏ unsafe trên hàm (trong assembly bật allowUnsafeCode): stackalloc + con trỏ chạy ngay
    name: 'DeclUnsafeMethod', line: 17,
    files: {
      'DeclUnsafeAsm/UnityLab.DiffTest.DeclUnsafe.asmdef': '{\n  "name": "UnityLab.DiffTest.DeclUnsafe",\n  "allowUnsafeCode": true,\n  "autoReferenced": true\n}\n',
      'DeclUnsafeAsm/DeclUnsafe.cs': ns('DeclUnsafeMethod', `
    public static class PtrMath
    {
        public static int Sum3(int a, int b, int c) => a + b + c;
        public static unsafe int OldUnsafe(int x) { int v = x; int* p = &v; return *p + 1; }
        public static string Run() => Sum3(2, 3, 4) + "|" + OldUnsafe(10);
    }`),
    },
    edits: {
      'DeclUnsafeAsm/DeclUnsafe.cs': (t) => t
        .replace('public static int Sum3(int a, int b, int c) => a + b + c;',
                 'public static unsafe int Sum3(int a, int b, int c) { int* buf = stackalloc int[3] { a * 2, b * 2, c * 2 }; return buf[0] + buf[1] + buf[2]; }')
        .replace('public static unsafe int OldUnsafe(int x) { int v = x; int* p = &v; return *p + 1; }',
                 'public static int OldUnsafe(int x) => x * 5;'),
    },
    probe: 'DiffTest.DeclUnsafeMethod.PtrMath.Run()',
  },
  {
    // 1.10 Property có thân đổi kiểu (int -> float) và thêm static: chỗ gọi chưa sửa đọc, gán đơn, += và ++ đều vá lại đúng
    name: 'DeclBodyPropTypeAndStatic', line: 17,
    wantNote: /type of property Energy changed \(int -> float\)/i,
    files: {
      'DeclBodyPropType.cs': ns('DeclBodyPropTypeAndStatic', `
    public class Reactor
    {
        float _e = 4f;
        static int _cap = 10;
        public int Energy { get => (int)_e; set => _e = value; }
        public int Cap { get => _cap; set => _cap = value; }
    }
    public static class UneditedReactorUse
    {
        public static string Touch(Reactor r)
        {
            r.Energy = 3;
            r.Energy += 2;
            r.Energy++;
            double e = r.Energy;
            return e.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
    public static class ReactorRun
    {
        public static string Run()
        {
            var r = new Reactor();
            string a = UneditedReactorUse.Touch(r);
            return a + "|" + r.Cap;
        }
    }`),
    },
    edits: {
      'DeclBodyPropType.cs': (t) => t
        .replace('public int Energy { get => (int)_e; set => _e = value; }', 'public float Energy { get => _e; set => _e = value + 0.5f; }')
        .replace('public int Cap { get => _cap; set => _cap = value; }', 'public static int Cap { get => _cap * 3; set => _cap = value; }')
        .replace('return a + "|" + r.Cap;', 'Reactor.Cap = 7;\n            return a + "|" + Reactor.Cap;'),
    },
    probe: 'DiffTest.DeclBodyPropTypeAndStatic.ReactorRun.Run()',
  },
  {
    // 1.11 Property có thân thêm set (get -> get + set) và bỏ set (get + set -> get): chỗ chỉ đọc chưa sửa vẫn chạy đúng
    name: 'DeclBodyPropAddRemoveSet', line: 17,
    files: {
      'DeclBodyPropAcc.cs': ns('DeclBodyPropAddRemoveSet', `
    public class Armor
    {
        int _shield = 5;
        int _tier = 2;
        public int Shield => _shield;
        public int Tier { get => _tier; set => _tier = value; }
    }
    public static class UneditedArmorRead
    {
        public static string Read(Armor a) => a.Shield + ":" + a.Tier;
    }
    public static class ArmorRun
    {
        public static string Run()
        {
            var a = new Armor();
            a.Tier = 3;
            return UneditedArmorRead.Read(a);
        }
    }`),
    },
    edits: {
      'DeclBodyPropAcc.cs': (t) => t
        .replace('public int Shield => _shield;', 'public int Shield { get => _shield; set => _shield = value * 2; }')
        .replace('public int Tier { get => _tier; set => _tier = value; }', 'public int Tier => _tier + 10;')
        .replace('a.Tier = 3;', 'a.Shield = 6;\n            a.Shield += 3;'),
    },
    probe: 'DiffTest.DeclBodyPropAddRemoveSet.ArmorRun.Run()',
  },
  {
    // 1.12 Overload: đổi kiểu trả về (int -> double) làm chỗ gọi chưa sửa chọn overload khác y hệt biên dịch đủ
    name: 'DeclOverloadResolution', line: 17,
    files: {
      'DeclOverloadA.cs': ns('DeclOverloadResolution', `
    public static class Formatter
    {
        public static string Format(int v) => "I:" + v;
        public static string Format(double v) => "D:" + v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    public class Sensor { public int Read() => 7; }`),
      'DeclOverloadB.cs': ns('DeclOverloadResolution', `
    public static class SensorPanel
    {
        public static string Show() => Formatter.Format(new Sensor().Read());
    }`),
    },
    edits: {
      'DeclOverloadA.cs': (t) => t.replace('public int Read() => 7;', 'public double Read() => 7.5;'),
    },
    probe: 'DiffTest.DeclOverloadResolution.SensorPanel.Show()',
  },
  {
    // 1.13 Từ chối: đổi kiểu trả về hàm virtual -> phải biên dịch đủ và báo rõ "virtual"
    name: 'DeclRefuseVirtual', line: 17, wantHot: false,
    wantReason: /virtual method/i,
    files: {
      'DeclRefuseVirt.cs': ns('DeclRefuseVirtual', `
    public class BaseUnit { public virtual int Power() => 3; }
    public static class UseUnit { public static string Run() => new BaseUnit().Power().ToString(); }`),
    },
    edits: {
      'DeclRefuseVirt.cs': (t) => t.replace('public virtual int Power() => 3;', 'public virtual float Power() => 3.5f;'),
    },
    probe: 'DiffTest.DeclRefuseVirtual.UseUnit.Run()',
  },
  {
    // 1.14 Từ chối: đổi kiểu trả về hàm cài đặt interface ngầm định (lớp cha có hàm cùng chữ ký nên mã mới vẫn hợp lệ, nhưng bảng interface của lớp con trong DLL cũ vẫn trỏ hàm cũ)
    name: 'DeclRefuseImplicitIface', line: 17, wantHot: false,
    wantReason: /implements interface member/i,
    files: {
      'DeclRefuseIface.cs': ns('DeclRefuseImplicitIface', `
    public interface IJobStep { int Exec(); }
    public class BaseStep { public int Exec() => 99; }
    public class StepImpl : BaseStep, IJobStep
    {
        public new int Exec() => 11;
    }
    public static class RunStep
    {
        public static string Run()
        {
            var s = new StepImpl();
            IJobStep ij = s;
            return s.Exec().ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + ij.Exec();
        }
    }`),
    },
    edits: {
      'DeclRefuseIface.cs': (t) => t.replace(
        'public new int Exec() => 11;',
        'public new float Exec() => 22.5f;'
      ),
    },
    probe: 'DiffTest.DeclRefuseImplicitIface.RunStep.Run()',
  },
  {
    // 1.15 Từ chối: hàm bị nhắc tên dạng chuỗi ("Pulse": Invoke / SendMessage) -> phải biên dịch đủ và báo rõ lý do chuỗi
    name: 'DeclRefuseStringInvoke', line: 17, wantHot: false,
    wantReason: /names it in a string/i,
    files: {
      'DeclRefuseStr.cs': ns('DeclRefuseStringInvoke', `
    public class Beacon
    {
        public int hits;
        public void Pulse() { hits += 1; }
        public static string TargetName() => "Pulse";
        public static string Run() { var b = new Beacon(); b.Pulse(); return TargetName() + ":" + b.hits; }
    }`),
    },
    edits: {
      'DeclRefuseStr.cs': (t) => t.replace('public void Pulse() { hits += 1; }', 'public bool Pulse() { hits += 5; return true; }'),
    },
    probe: 'DiffTest.DeclRefuseStringInvoke.Beacon.Run()',
  },
  {
    // 1.15c Hàm mới dùng chuỗi nội suy gọi hàm có sẵn: $"Row {RowLabel(i)}" (H4 trên large project). Bản vá viết lại lời gọi thành
    // global::...RowLabel(i) trong lỗ {..}; không bọc ngoặc thì ':' bị hiểu là phần định dạng và bản vá không biên dịch -> phải vá nóng
    name: 'NewMethodInterpolationCallHot', line: 17,
    files: {
      'InterpCall.cs': ns('NewMethodInterpolationCallHot', `
    public static class RowDisplay
    {
        public static int RowLabel(int rowIndex) { return rowIndex + 1; }
        public static string Run() => RowLabel(4).ToString();
    }`),
    },
    edits: {
      'InterpCall.cs': (t) => t
        .replace('public static string Run() => RowLabel(4).ToString();',
          'public static string RowTitle(int rowIndex) => $"Row {RowLabel(rowIndex)} of {RowLabel(9):D2}";\n        public static string Run() => RowTitle(4);'),
    },
    probe: 'DiffTest.NewMethodInterpolationCallHot.RowDisplay.Run()',
  },
  {
    // 1.15b Tên hàm chỉ xuất hiện dạng ""Blink"" bên trong một chuỗi verbatim dài (mã shader nhúng, như large project
    // YamlShaderPostprocessor: _Step (""Step"", Range(0, 1))): không phải chuỗi có giá trị bằng tên -> vẫn vá nóng
    name: 'DeclVerbatimEscapedNameHot', line: 17,
    files: {
      'DeclVerbatimName.cs': ns('DeclVerbatimEscapedNameHot', `
    public class Fader
    {
        public int hits;
        public void Blink() { hits += 1; }
        public const string Shader = @"Properties { _Blink (""Blink"", Range(0, 1)) = 0 }";
        public static string Run() { var f = new Fader(); f.Blink(); return f.hits + ":" + Shader.Length; }
    }`),
    },
    edits: {
      'DeclVerbatimName.cs': (t) => t.replace('public void Blink() { hits += 1; }', 'public bool Blink() { hits += 5; return true; }'),
    },
    probe: 'DiffTest.DeclVerbatimEscapedNameHot.Fader.Run()',
  },

  // --- Việc 2: Field mới và auto-property { get; set; } mới trong class generic (7 ca) ---
  {
    // 2.1 Field instance mới phụ thuộc T + khởi tạo new List<T>() và default(T), đọc cả trên object tạo trước bản vá và qua eval
    name: 'GenClassNewInstanceFields', line: 17,
    files: {
      'GenInstFields.cs': ns('GenClassNewInstanceFields', `
    public class Box<T>
    {
        public T seed;
        public Box(T s) { seed = s; }
    }
    public static class GenBoxHub
    {
        public static Box<int> PreInt;
        public static Box<string> PreStr;
        public static string Run() => PreInt.seed + "|" + PreStr.seed;
    }`),
    },
    setup: 'DiffTest.GenClassNewInstanceFields.GenBoxHub.PreInt = new DiffTest.GenClassNewInstanceFields.Box<int>(4); DiffTest.GenClassNewInstanceFields.GenBoxHub.PreStr = new DiffTest.GenClassNewInstanceFields.Box<string>("hi"); return 1;',
    edits: {
      'GenInstFields.cs': (t) => t
        .replace('public T seed;', 'public T seed;\n        public T backup = default(T);\n        public List<T> log = new List<T>();\n        public int touches = 2;')
        .replace('public static string Run() => PreInt.seed + "|" + PreStr.seed;',
          `public static string Run()
        {
            PreInt.log.Add(PreInt.seed + 10);
            PreInt.touches += 3;
            PreStr.log.Add(PreStr.seed + "!");
            var fresh = new Box<UnityEngine.Vector2>(new UnityEngine.Vector2(1, 2));
            fresh.log.Add(fresh.seed);
            return PreInt.log[0] + "|" + PreInt.backup + "|" + PreInt.touches + "|" + PreStr.log[0] + "|" + (PreStr.backup ?? "null") + "|" + fresh.log.Count;
        }`),
    },
    probe: 'DiffTest.GenClassNewInstanceFields.GenBoxHub.Run()',
  },
  {
    // 2.2 Auto-property { get; set; } mới trong class generic nhiều tham số kiểu Slot<K, V>
    name: 'GenClassNewAutoProps', line: 17,
    files: {
      'GenAutoProps.cs': ns('GenClassNewAutoProps', `
    public class Slot<K, V>
    {
        public K Key;
        public Slot(K k) { Key = k; }
    }
    public static class UseSlot
    {
        public static string Run()
        {
            var a = new Slot<string, int>("hp");
            var b = new Slot<int, string>(7);
            return a.Key + "|" + b.Key;
        }
    }`),
    },
    edits: {
      'GenAutoProps.cs': (t) => t
        .replace('public K Key;', 'public K Key;\n        public V Value { get; set; } = default;\n        public Dictionary<K, V> Extra { get; set; } = new Dictionary<K, V>();')
        .replace('return a.Key + "|" + b.Key;',
          'a.Value = 42; a.Extra[a.Key] = 99; b.Value = "ok"; b.Extra[b.Key] = "seven";\n            return a.Value + "|" + a.Extra["hp"] + "|" + b.Value + "|" + b.Extra[7];'),
    },
    probe: 'DiffTest.GenClassNewAutoProps.UseSlot.Run()',
  },
  {
    // 2.3 Field static và auto-property static mới trong class generic: mỗi kiểu đóng (Box<int> vs Box<string> vs Box<float>) giữ giá trị riêng!
    name: 'GenClassNewStaticPerClosedType', line: 17,
    files: {
      'GenStaticClosed.cs': ns('GenClassNewStaticPerClosedType', `
    public class Counter<T>
    {
        public T dummy;
    }
    public static class UseCounter
    {
        public static string Run() => "base";
    }`),
    },
    edits: {
      'GenStaticClosed.cs': (t) => t
        .replace('public T dummy;', 'public T dummy;\n        public static int count = 10;\n        public static List<T> items { get; set; } = new List<T>();')
        .replace('public static string Run() => "base";',
          `public static string Run()
        {
            Counter<int>.count = 10;
            Counter<string>.count = 10;
            Counter<float>.count = 10;
            Counter<int>.items = new List<int>();
            Counter<string>.items = new List<string>();
            Counter<int>.count += 5;
            Counter<string>.count += 100;
            Counter<float>.count += 1;
            Counter<int>.items.Add(7);
            Counter<string>.items.Add("a");
            Counter<string>.items.Add("b");
            return Counter<int>.count + "|" + Counter<string>.count + "|" + Counter<float>.count + "|" + Counter<int>.items.Count + "|" + Counter<string>.items.Count;
        }`),
    },
    probe: 'DiffTest.GenClassNewStaticPerClosedType.UseCounter.Run() + "|" + DiffTest.GenClassNewStaticPerClosedType.Counter<int>.count + ":" + DiffTest.GenClassNewStaticPerClosedType.Counter<string>.count',
  },
  {
    // 2.4 Class lồng trong class generic (Outer<T>.Inner): field instance dùng T và field static tách riêng theo từng Outer<T> đóng
    name: 'GenNestedClassNewFields', line: 17,
    files: {
      'GenNested.cs': ns('GenNestedClassNewFields', `
    public class Outer<T>
    {
        public class Inner
        {
            public int id;
        }
    }
    public static class UseNested
    {
        public static string Run() => new Outer<int>.Inner { id = 1 }.id + "|" + new Outer<string>.Inner { id = 2 }.id;
    }`),
    },
    edits: {
      'GenNested.cs': (t) => t
        .replace('public int id;', 'public int id;\n            public T payload = default(T);\n            public static int tag = 3;')
        .replace('public static string Run() => new Outer<int>.Inner { id = 1 }.id + "|" + new Outer<string>.Inner { id = 2 }.id;',
          `public static string Run()
        {
            Outer<int>.Inner.tag = 11;
            Outer<string>.Inner.tag = 22;
            var ni = new Outer<int>.Inner { id = 1 };
            ni.payload = 99;
            var ns2 = new Outer<string>.Inner { id = 2 };
            ns2.payload = "hello";
            return ni.payload + "|" + ns2.payload + "|" + Outer<int>.Inner.tag + "|" + Outer<string>.Inner.tag;
        }`),
    },
    probe: 'DiffTest.GenNestedClassNewFields.UseNested.Run()',
  },
  {
    // 2.5 Kế thừa từ class generic đóng (class IntRepo : Repo<int>, StrRepo : Repo<string>): dùng chung static với đúng lớp cha đóng
    name: 'GenClosedSubclassNewFields', line: 17,
    files: {
      'GenSub.cs': ns('GenClosedSubclassNewFields', `
    public class Repo<T> { public int ver = 1; }
    public class IntRepo : Repo<int> { }
    public class StrRepo : Repo<string> { }
    public static class UseRepo
    {
        public static string Run() => new IntRepo().ver + "|" + new StrRepo().ver;
    }`),
    },
    edits: {
      'GenSub.cs': (t) => t
        .replace('public int ver = 1;', 'public int ver = 1;\n        public List<T> list = new List<T>();\n        public T Last { get; set; }\n        public static int shared = 0;')
        .replace('public static string Run() => new IntRepo().ver + "|" + new StrRepo().ver;',
          `public static string Run()
        {
            Repo<int>.shared = 0;
            Repo<string>.shared = 0;
            IntRepo.shared = 40;
            StrRepo.shared = 90;
            var ir = new IntRepo();
            ir.list.Add(8);
            ir.Last = 8;
            var sr = new StrRepo();
            sr.list.Add("z");
            sr.Last = "z";
            return Repo<int>.shared + "|" + Repo<string>.shared + "|" + ir.list[0] + ":" + ir.Last + "|" + sr.list[0] + ":" + sr.Last;
        }`),
    },
    probe: 'DiffTest.GenClosedSubclassNewFields.UseRepo.Run()',
  },
  {
    // 2.6 Từ chối: struct generic thêm field -> phải biên dịch đủ và báo rõ struct layout
    name: 'GenStructNewFieldRefused', line: 17, wantHot: false,
    wantReason: /struct.*memory layout/i,
    files: {
      'GenStructRefuse.cs': ns('GenStructNewFieldRefused', `
    public struct Pair<T> { public T a; }
    public static class UsePair { public static string Run() { var p = new Pair<int> { a = 3 }; return p.a.ToString(); } }`),
    },
    edits: {
      'GenStructRefuse.cs': (t) => t
        .replace('public struct Pair<T> { public T a; }', 'public struct Pair<T> { public T a; public T b; }')
        .replace('var p = new Pair<int> { a = 3 }; return p.a.ToString();', 'var p = new Pair<int> { a = 3, b = 7 }; return p.a + ":" + p.b;'),
    },
    probe: 'DiffTest.GenStructNewFieldRefused.UsePair.Run()',
  },
  {
    // 2.7 Từ chối: auto-property chỉ có { get; } trong class generic -> phải biên dịch đủ và báo rõ { get; set; }
    name: 'GenAutoPropGetOnlyRefused', line: 17, wantHot: false,
    wantReason: /get; set;/i,
    files: {
      'GenPropRefuse.cs': ns('GenAutoPropGetOnlyRefused', `
    public class Wrap<T> { public int n = 1; }
    public static class UseWrap { public static string Run() => new Wrap<int>().n.ToString(); }`),
    },
    edits: {
      'GenPropRefuse.cs': (t) => t
        .replace('public int n = 1;', 'public int n = 1; public T ReadOnly { get; }')
        .replace('new Wrap<int>().n.ToString()', '(new Wrap<int>().n + new Wrap<int>().ReadOnly).ToString()'),
    },
    probe: 'DiffTest.GenAutoPropGetOnlyRefused.UseWrap.Run()',
  },

  // --- Việc 3: Đổi modifier kiểu không đổi bố cục + tách sang file partial mới (5 ca) ---
  {
    // 3.1 Thêm / bỏ sealed trên class không có lớp kế thừa: vá nóng ngay
    name: 'TypeModAddRemoveSealed', line: 17,
    wantNote: /modifiers of type .* changed/i,
    files: {
      'TypeModSealed.cs': ns('TypeModAddRemoveSealed', `
    public class OpenLeaf { public int Calc() => 2; }
    public sealed class ClosedLeaf { public int Calc() => 3; }
    public static class UseLeaves { public static string Run() => new OpenLeaf().Calc() + "|" + new ClosedLeaf().Calc(); }`),
    },
    edits: {
      'TypeModSealed.cs': (t) => t
        .replace('public class OpenLeaf { public int Calc() => 2; }', 'public sealed class OpenLeaf { public int Calc() => 20; }')
        .replace('public sealed class ClosedLeaf { public int Calc() => 3; }', 'public class ClosedLeaf { public int Calc() => 30; }'),
    },
    probe: 'DiffTest.TypeModAddRemoveSealed.UseLeaves.Run()',
  },
  {
    // 3.2 Thêm unsafe trên class và struct (thân hàm bên trong dùng con trỏ mà không cần ghi unsafe riêng trên hàm)
    name: 'TypeModAddUnsafeClassAndStruct', line: 17,
    files: {
      'TypeModUnsafeAsm/UnityLab.DiffTest.TypeModUnsafe.asmdef': '{\n  "name": "UnityLab.DiffTest.TypeModUnsafe",\n  "allowUnsafeCode": true,\n  "autoReferenced": true\n}\n',
      'TypeModUnsafeAsm/TypeModUnsafe.cs': ns('TypeModAddUnsafeClassAndStruct', `
    public class BufClass
    {
        public int Compute(int x) => x + 1;
    }
    public struct BufStruct
    {
        public static int SumPair(int a, int b) => a + b;
    }
    public static class UseBuf
    {
        public static string Run() => new BufClass().Compute(5) + "|" + BufStruct.SumPair(4, 6);
    }`),
    },
    edits: {
      'TypeModUnsafeAsm/TypeModUnsafe.cs': (t) => t
        .replace('public class BufClass\n    {\n        public int Compute(int x) => x + 1;\n    }',
                 'public unsafe class BufClass\n    {\n        public int Compute(int x) { int* p = stackalloc int[2] { x, x * 3 }; return p[0] + p[1]; }\n    }')
        .replace('public struct BufStruct\n    {\n        public static int SumPair(int a, int b) => a + b;\n    }',
                 'public unsafe partial struct BufStruct\n    {\n        public static int SumPair(int a, int b) { int* q = stackalloc int[2] { a * 10, b * 10 }; return q[0] + q[1]; }\n    }'),
    },
    probe: 'DiffTest.TypeModAddUnsafeClassAndStruct.UseBuf.Run()',
  },
  {
    // 3.3 Thêm partial và chuyển thành viên sang một file .cs partial MỚI (kèm sửa thân hàm chuyển sang + thêm field mới ở file mới)
    name: 'TypeModNewPartialFileMove', line: 17,
    files: {
      'MovePart/Hero.cs': ns('TypeModNewPartialFileMove', `
    public class Hero
    {
        public int BaseAtk() => 10;
        public int Combo(int hits) => BaseAtk() * hits;
        public static string Run()
        {
            var h = new Hero();
            return h.Combo(3).ToString();
        }
    }`),
    },
    edits: {
      'MovePart/Hero.cs': ns('TypeModNewPartialFileMove', `
    public partial class Hero
    {
        public int BaseAtk() => 10;
        public static string Run()
        {
            var h = new Hero();
            return (h.Combo(3) + h.bonus).ToString();
        }
    }`),
      'MovePart/Hero.Combat.cs': ns('TypeModNewPartialFileMove', `
    public partial class Hero
    {
        public int bonus = 7;
        public int Combo(int hits) => BaseAtk() * hits * 2 + Helper();
        int Helper() => 5;
    }`),
    },
    probe: 'DiffTest.TypeModNewPartialFileMove.Hero.Run()',
  },
  {
    // 3.4 Từ chối: thêm interface / đổi base list trên khai báo kiểu -> phải biên dịch đủ và báo rõ base class / interfaces
    name: 'TypeModRefuseBaseChange', line: 17, wantHot: false,
    wantReason: /base class or implemented interfaces/i,
    files: {
      'TypeModBaseRefuse.cs': ns('TypeModRefuseBaseChange', `
    public interface ITag { string Tag(); }
    public class Widget { public string Tag() => "w1"; }
    public static class UseWidget { public static string Run() => new Widget().Tag(); }`),
    },
    edits: {
      'TypeModBaseRefuse.cs': (t) => t.replace('public class Widget { public string Tag() => "w1"; }', 'public class Widget : ITag { public string Tag() => "w2"; }'),
    },
    probe: 'DiffTest.TypeModRefuseBaseChange.UseWidget.Run()',
  },
  {
    // 3.5 Từ chối: bỏ sealed đồng thời thêm lớp con kế thừa từ kiểu đó (kiểu đang nạp trong Mono vẫn mang cờ sealed) -> biên dịch đủ
    name: 'TypeModRefuseUnsealWithSubclass', line: 17, wantHot: false,
    wantReason: /removed sealed.*still sealed/i,
    files: {
      'TypeModUnsealSub.cs': ns('TypeModRefuseUnsealWithSubclass', `
    public sealed class Vault { public int Open() => 9; }
    public static class UseVault { public static string Run() => new Vault().Open().ToString(); }`),
    },
    edits: {
      'TypeModUnsealSub.cs': (t) => t
        .replace('public sealed class Vault { public int Open() => 9; }', 'public class Vault { public int Open() => 9; }\n    public class SubVault : Vault { public int Extra() => Open() + 1; }')
        .replace('new Vault().Open().ToString()', 'new SubVault().Extra().ToString()'),
    },
    probe: 'DiffTest.TypeModRefuseUnsealWithSubclass.UseVault.Run()',
  },

  // --- Duyệt REVIEW-1: H1, H2, H3, M1 và các mục nhỏ ---
  {
    // H1a: Chỉ đổi tên tham số -> detour tại chỗ (SendMessage theo tên ghép lúc chạy + delegate cũ chạy code mới),
    // đồng thời chỗ gọi chưa sửa dùng đối số đặt tên (Calc(a: 3, b: 7) khi đổi thứ tự tên a, b) được vá lại qua Holder
    name: 'ParamRenameDetourAndNamedArgs', line: 17,
    files: {
      'ParamRename.cs': ns('ParamRenameDetourAndNamedArgs', `
    public class Jumper : UnityEngine.MonoBehaviour
    {
        public string log = "";
        void OnJump(int value) { log += "old:" + (value * 2) + ";"; }
        public Action<int> BindSelf() => OnJump;
    }
    public static class JumpMath
    {
        public static Action<int> PreDel;
        public static Jumper PreHost;
        public static int Calc(int a, int b) => a * 10 + b;
    }
    public static class UneditedNamedCaller
    {
        public static int CallNamed() => JumpMath.Calc(a: 3, b: 7);
    }
    public static class JumpProbe
    {
        public static string Setup()
        {
            if ((object)JumpMath.PreHost != null && JumpMath.PreHost != null)
                UnityEngine.Object.DestroyImmediate(JumpMath.PreHost.gameObject);
            var go = new UnityEngine.GameObject("ParamRenameGo");
            JumpMath.PreHost = go.AddComponent<Jumper>();
            JumpMath.PreDel = JumpMath.PreHost.BindSelf();
            return "1";
        }
        public static string Run()
        {
            try
            {
                JumpMath.PreHost.log = "";
                JumpMath.PreDel(4);
                JumpMath.PreHost.gameObject.SendMessage("On" + "Jump", 5);
                return JumpMath.PreHost.log + UneditedNamedCaller.CallNamed();
            }
            finally
            {
                if ((object)JumpMath.PreHost != null && JumpMath.PreHost != null)
                    UnityEngine.Object.DestroyImmediate(JumpMath.PreHost.gameObject);
                JumpMath.PreHost = null;
            }
        }
    }`),
    },
    setup: 'DiffTest.ParamRenameDetourAndNamedArgs.JumpProbe.Setup(); return 1;',
    edits: {
      'ParamRename.cs': (t) => t
        .replace('void OnJump(int value) { log += "old:" + (value * 2) + ";"; }', 'void OnJump(int input) { log += "new:" + (input * 8) + ";"; }')
        .replace('public static int Calc(int a, int b) => a * 10 + b;', 'public static int Calc(int b, int a) => b * 100 + a;'),
    },
    probe: 'DiffTest.ParamRenameDetourAndNamedArgs.JumpProbe.Run()',
  },
  {
    // H1b: Từ chối đổi chữ ký callback Editor / AssetPostprocessor (OnSceneGUI, CreateGUI, OnPostprocess*...)
    name: 'EditorCallbackDeclRefused', line: 17, wantHot: false,
    wantReason: /Unity message/i,
    files: {
      'EditorCbRefuse.cs': ns('EditorCallbackDeclRefused', `
    public class SceneTool
    {
        public int calls = 1;
        public void OnSceneGUI() { calls += 2; }
        public static string Run() { var t = new SceneTool(); t.OnSceneGUI(); return t.calls.ToString(); }
    }`),
    },
    edits: {
      'EditorCbRefuse.cs': (t) => t
        .replace('public void OnSceneGUI() { calls += 2; }', 'public bool OnSceneGUI() { calls += 20; return true; }'),
    },
    probe: 'DiffTest.EditorCallbackDeclRefused.SceneTool.Run()',
  },
  {
    // H2a: Lambda đăng ký trong OnEnable (không sửa) gọi Spawn(); Spawn đổi void -> bool rồi bấm nút sau bản vá phải chạy bản mới
    name: 'DeclLambdaInOnEnableVoidToBool', line: 17,
    files: {
      'DeclOnEnableLambda.cs': ns('DeclLambdaInOnEnableVoidToBool', `
    public class BtnBox
    {
        public UnityEngine.Events.UnityEvent onClick = new UnityEngine.Events.UnityEvent();
    }
    public class SpawnPanel
    {
        public BtnBox btn = new BtnBox();
        public string log = "";
        public void OnEnable() { btn.onClick.AddListener(() => Spawn()); }
        public void Spawn() { log += "A;"; }
    }
    public static class PanelHub
    {
        public static SpawnPanel P;
        public static void Setup() { P = new SpawnPanel(); P.OnEnable(); }
        public static string Click() { P.log = ""; P.btn.onClick.Invoke(); return P.log; }
    }`),
    },
    setup: 'DiffTest.DeclLambdaInOnEnableVoidToBool.PanelHub.Setup(); return 1;',
    edits: {
      'DeclOnEnableLambda.cs': (t) => t
        .replace('public void Spawn() { log += "A;"; }', 'public bool Spawn() { log += "B;"; return true; }'),
    },
    probe: 'DiffTest.DeclLambdaInOnEnableVoidToBool.PanelHub.Click()',
  },
  {
    // H2b: Coroutine đang chạy dở trong chỗ gọi chưa sửa (while(true) { Spawn(); yield return null; }) khi Spawn đổi void -> bool
    name: 'DeclCoroutineInFlightVoidToBool', line: 17, play: 'during', frames: 5,
    files: {
      'DeclInFlightCoro.cs': ns('DeclCoroutineInFlightVoidToBool', `
    public class InFlightLoopHost : UnityEngine.MonoBehaviour
    {
        public int countA;
        public int countB;
        public void Spawn() { countA++; }
        public System.Collections.IEnumerator Loop()
        {
            while (true)
            {
                Spawn();
                yield return null;
            }
        }
    }
    public static class LoopHub { public static InFlightLoopHost H; }`),
    },
    setup: [
      'var go = new UnityEngine.GameObject("DeclInFlightCoro"); DiffTest.DeclCoroutineInFlightVoidToBool.LoopHub.H = go.AddComponent<DiffTest.DeclCoroutineInFlightVoidToBool.InFlightLoopHost>(); DiffTest.DeclCoroutineInFlightVoidToBool.LoopHub.H.StartCoroutine(DiffTest.DeclCoroutineInFlightVoidToBool.LoopHub.H.Loop()); return 1;',
      160,
    ],
    edits: {
      'DeclInFlightCoro.cs': (t) => t
        .replace('public void Spawn() { countA++; }', 'public bool Spawn() { countB++; return true; }'),
    },
    after: 'DiffTest.DeclCoroutineInFlightVoidToBool.LoopHub.H.countB = 0; return 1;',
    probe: '(DiffTest.DeclCoroutineInFlightVoidToBool.LoopHub.H.countB > 0).ToString()',
    hotCheck: '(DiffTest.DeclCoroutineInFlightVoidToBool.LoopHub.H.countA > 0 && DiffTest.DeclCoroutineInFlightVoidToBool.LoopHub.H.countB > 0).ToString()',
    hotExpect: /^True$/,
  },
  {
    // H2c: Đổi kiểu trả về (void -> bool) rồi sửa thân liên tiếp 2 lần nữa: cả lambda OnEnable cũ lẫn delegate bọc tạo ở thế hệ 1 đều nối tới thế hệ 3
    name: 'DeclChainConsecutiveBodyEdits', line: 17,
    files: {
      'DeclChain3.cs': ns('DeclChainConsecutiveBodyEdits', `
    public class ChainHost
    {
        public UnityEngine.Events.UnityEvent onClick = new UnityEngine.Events.UnityEvent();
        public string log = "";
        public void OnEnable() { onClick.AddListener(() => Spawn()); }
        public void Spawn() { log += "A;"; }
    }
    public static class ChainHub
    {
        public static ChainHost H;
        public static Func<bool> SavedGen1;
        public static string midLog = "";
        public static void Setup()
        {
            H = new ChainHost();
            H.OnEnable();
            SavedGen1 = null;
            midLog = "";
        }
        public static string RunBoth()
        {
            H.log = "";
            H.onClick.Invoke();
            bool ok = SavedGen1 != null && SavedGen1();
            return H.log + ":" + ok;
        }
    }`),
    },
    setup: 'DiffTest.DeclChainConsecutiveBodyEdits.ChainHub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'DeclChain3.cs': (t) => t.replace(
            'public void Spawn() { log += "A;"; }',
            'public bool Spawn() { log += "B1;"; return true; }\n        public void CaptureGen1() { ChainHub.SavedGen1 = this.Spawn; }',
          ),
        },
        after: 'DiffTest.DeclChainConsecutiveBodyEdits.ChainHub.H.CaptureGen1(); DiffTest.DeclChainConsecutiveBodyEdits.ChainHub.midLog += DiffTest.DeclChainConsecutiveBodyEdits.ChainHub.RunBoth() + "|"; return 1;',
      },
      {
        edits: { 'DeclChain3.cs': (t) => t.replace('log += "B1;";', 'log += "B2;";') },
        after: 'DiffTest.DeclChainConsecutiveBodyEdits.ChainHub.midLog += DiffTest.DeclChainConsecutiveBodyEdits.ChainHub.RunBoth() + "|"; return 1;',
      },
      {
        edits: { 'DeclChain3.cs': (t) => t.replace('log += "B2;";', 'log += "B3;";') },
      },
    ],
    probe: 'DiffTest.DeclChainConsecutiveBodyEdits.ChainHub.RunBoth()',
    hotCheck: 'DiffTest.DeclChainConsecutiveBodyEdits.ChainHub.midLog',
    hotExpect: /^B1;B1;:True\|B2;B2;:True\|$/,
  },
  {
    // H2d: Ca không thunk được (int -> float) được gọi bên trong lambda ở hàm chưa sửa -> biên dịch đủ kèm lý do
    name: 'DeclNonThunkUneditedLambdaRefused', line: 17, wantHot: false,
    wantReason: /unedited lambda|local function/i,
    files: {
      'DeclNonThunkLam.cs': ns('DeclNonThunkUneditedLambdaRefused', `
    public class RateBox
    {
        public Func<double> F;
        public void Bind() { F = () => Rate(); }
        public int Rate() => 2;
    }
    public static class RateHub
    {
        public static RateBox B;
        public static void Setup() { B = new RateBox(); B.Bind(); }
        public static string Run() => B.F().ToString(System.Globalization.CultureInfo.InvariantCulture);
    }`),
    },
    setup: 'DiffTest.DeclNonThunkUneditedLambdaRefused.RateHub.Setup(); return 1;',
    edits: {
      'DeclNonThunkLam.cs': (t) => t.replace('public int Rate() => 2;', 'public float Rate() => 3.5f;'),
    },
    probe: 'DiffTest.DeclNonThunkUneditedLambdaRefused.RateHub.Run()',
  },
  {
    // H2e: Ca không thunk được (int -> string) được gọi bên trong iterator / coroutine chưa sửa -> biên dịch đủ kèm lý do
    name: 'DeclNonThunkInFlightIteratorRefused', line: 17, wantHot: false,
    wantReason: /unedited async \/ iterator/i,
    files: {
      'DeclNonThunkIter.cs': ns('DeclNonThunkInFlightIteratorRefused', `
    public class StepRunner
    {
        public string last = "";
        public int Calc() => 1;
        public System.Collections.IEnumerator Walk()
        {
            yield return null;
            last = Calc().ToString();
        }
    }
    public static class RunnerHub
    {
        public static System.Collections.IEnumerator It;
        public static StepRunner R;
        public static void Setup() { R = new StepRunner(); It = R.Walk(); It.MoveNext(); }
        public static string Finish() { It.MoveNext(); return R.last; }
    }`),
    },
    setup: 'DiffTest.DeclNonThunkInFlightIteratorRefused.RunnerHub.Setup(); return 1;',
    edits: {
      'DeclNonThunkIter.cs': (t) => t.replace('public int Calc() => 1;', 'public string Calc() => "updated";'),
    },
    probe: 'DiffTest.DeclNonThunkInFlightIteratorRefused.RunnerHub.Finish()',
  },
  {
    // H3 + REVIEW-2: Toán tử ??= trên property đổi khai báo, property mới có thân (instance + static) với UnityEngine.Object đã Destroy, và property Nullable<int> (kiểu trả về int vs int?)
    name: 'PropNullCoalesceDestroyedUnityObj', line: 17,
    files: {
      'PropNullCoalesce.cs': ns('PropNullCoalesceDestroyedUnityObj', `
    public class GoSlot
    {
        UnityEngine.Object _main;
        UnityEngine.GameObject _bodyNew;
        static UnityEngine.GameObject _staticBody;
        int? _opt;
        public UnityEngine.Object Main { get => _main; set => _main = value; }
        public static string Pick(int v) => "int:" + v;
        public static string Pick(int? v) => "nullable:" + (v.HasValue ? v.Value.ToString() : "null");
        public static string Run() => "init";
    }`),
    },
    edits: {
      'PropNullCoalesce.cs': (t) => t
        .replace('public UnityEngine.Object Main { get => _main; set => _main = value; }',
                 'public UnityEngine.GameObject Main { get => (UnityEngine.GameObject)_main; set => _main = value; }\n        public UnityEngine.GameObject BodyNew { get => _bodyNew; set => _bodyNew = value; }\n        public static UnityEngine.GameObject StaticBody { get => _staticBody; set => _staticBody = value; }\n        public int? Opt { get => _opt; set => _opt = value; }')
        .replace('public static string Run() => "init";',
          `public static string Run()
        {
            var dead = new UnityEngine.GameObject("DeadTarget");
            var live = new UnityEngine.GameObject("LiveFallback");
            try
            {
                var s = new GoSlot();
                s.Main = dead;
                s.BodyNew = dead;
                StaticBody = dead;
                UnityEngine.Object.DestroyImmediate(dead);
                var r1 = (s.Main ??= live);
                var r2 = (s.BodyNew ??= live);
                var r3 = (StaticBody ??= live);
                StaticBody = null;
                var r4 = (StaticBody ??= live);
                string o1 = Pick(s.Opt ??= 5);
                string o2 = Pick(s.Opt ??= 9);
                s.Opt = null;
                int? none = null;
                string o3 = Pick(s.Opt ??= none);
                return object.ReferenceEquals(r1, dead) + "|" + object.ReferenceEquals(r2, dead) + "|"
                     + object.ReferenceEquals(r3, dead) + "|" + object.ReferenceEquals(r4, live) + "|"
                     + o1 + "|" + o2 + "|" + o3;
            }
            finally
            {
                StaticBody = null;
                if ((object)live != null && live != null) UnityEngine.Object.DestroyImmediate(live);
            }
        }`),
    },
    probe: 'DiffTest.PropNullCoalesceDestroyedUnityObj.GoSlot.Run()',
  },
  {
    // M1: Chuyển Gone(Object o) => o == null từ Hero.cs (using UnityEngine;) sang Hero.Extra.cs (chỉ using System;) đổi nghĩa Object và == -> biên dịch đủ
    name: 'PartialMoveChangedUsingsRefused', line: 17, wantHot: false,
    wantReason: /moved .* signature|binds to/i,
    files: {
      'MoveUsing/Hero.cs': `// difftest (deleted after the run)
using UnityEngine;
namespace DiffTest.PartialMoveChangedUsingsRefused
{
    public class Hero
    {
        public bool Gone(Object o) => o == null;
        public static string Run()
        {
            var go = new GameObject("MoveUsingDead");
            Object.DestroyImmediate(go);
            return new Hero().Gone(go).ToString();
        }
    }
}
`,
    },
    edits: {
      'MoveUsing/Hero.cs': `// difftest (deleted after the run)
using UnityEngine;
namespace DiffTest.PartialMoveChangedUsingsRefused
{
    public partial class Hero
    {
        public static string Run()
        {
            var go = new GameObject("MoveUsingDead");
            Object.DestroyImmediate(go);
            return new Hero().Gone(go).ToString();
        }
    }
}
`,
      'MoveUsing/Hero.Extra.cs': `// difftest (deleted after the run)
using System;
namespace DiffTest.PartialMoveChangedUsingsRefused
{
    public partial class Hero
    {
        public bool Gone(Object o) => o == null;
    }
}
`,
    },
    probe: 'DiffTest.PartialMoveChangedUsingsRefused.Hero.Run()',
  },
  {
    // Nhỏ 1: Tạo method group từ extension method mới trên receiver null (Func<bool> f = s.IsBlank; với s == null) không ném ArgumentNullException
    name: 'AddedExtMethodGroupNullReceiver', line: 17,
    files: {
      'ExtNullRecv.cs': ns('AddedExtMethodGroupNullReceiver', `
    public static class StrExt
    {
        public static int OldLen(this string s) => s == null ? 0 : s.Length;
    }
    public static class ExtProbe
    {
        public static string Run() => ((string)null).OldLen().ToString();
    }`),
    },
    edits: {
      'ExtNullRecv.cs': (t) => t
        .replace('public static int OldLen(this string s) => s == null ? 0 : s.Length;',
                 'public static int OldLen(this string s) => s == null ? 0 : s.Length;\n        public static bool IsBlank(this string s) => string.IsNullOrEmpty(s);')
        .replace('public static string Run() => ((string)null).OldLen().ToString();',
                 'public static string Run() { string s = null; Func<bool> f = s.IsBlank; string t = "hi"; Func<bool> g = t.IsBlank; return f() + "|" + g(); }'),
    },
    probe: 'DiffTest.AddedExtMethodGroupNullReceiver.ExtProbe.Run()',
  },
  {
    // Nhỏ 2: Leaf : Mid, ITick với Mid.Tick dùng new che Base.Tick; đổi kiểu trả về làm Mid.Tick khớp ITick trên lớp con Leaf -> biên dịch đủ
    name: 'DerivedInterfaceRebindViaNewRefused', line: 17, wantHot: false,
    wantReason: /implements interface member/i,
    files: {
      'DerivedIfaceNew.cs': ns('DerivedInterfaceRebindViaNewRefused', `
    public interface ITick { int Tick(); }
    public class Base { public int Tick() => 1; }
    public class Mid : Base { public new void Tick() { } }
    public class Leaf : Mid, ITick { }
    public static class UseLeaf
    {
        public static string Run() => ((ITick)new Leaf()).Tick().ToString();
    }`),
    },
    edits: {
      'DerivedIfaceNew.cs': (t) => t
        .replace('public new void Tick() { }', 'public new int Tick() => 9;'),
    },
    probe: 'DiffTest.DerivedInterfaceRebindViaNewRefused.UseLeaf.Run()',
  },

  // --- Duyệt REVIEW-2: C2, C3, C4, C5, L1-L4 và các ca difftest còn thiếu ---
  {
    // Thunk instance -> static thật sự được gọi qua delegate tạo trước bản vá và qua lambda chưa sửa
    name: 'DeclStaticThunkFromOldDelegate', line: 17,
    files: {
      'DeclStaticThunk.cs': ns('DeclStaticThunkFromOldDelegate', `
    public class Svc
    {
        public static string log = "";
        public UnityEngine.Events.UnityEvent onClick = new UnityEngine.Events.UnityEvent();
        public int bias = 99;
        public void Fire(int x) { log += "instF:" + (x + bias) + ";"; }
        public void Calc(int x) { log += "instC:" + (x + bias) + ";"; }
        public void Bind()
        {
            Hub.PreDel = Fire;
            onClick.AddListener(() => Calc(7));
        }
    }
    public static class Hub
    {
        public static Svc S;
        public static Action<int> PreDel;
        public static void Setup() { S = new Svc(); S.Bind(); }
        public static string Run()
        {
            Svc.log = "";
            PreDel(4);
            S.onClick.Invoke();
            return Svc.log;
        }
    }`),
    },
    setup: 'DiffTest.DeclStaticThunkFromOldDelegate.Hub.Setup(); return 1;',
    edits: {
      'DeclStaticThunk.cs': (t) => t
        .replace('public void Fire(int x) { log += "instF:" + (x + bias) + ";"; }', 'public static void Fire(int x) { log += "statF:" + (x * 10) + ";"; }')
        .replace('public void Calc(int x) { log += "instC:" + (x + bias) + ";"; }', 'public static int Calc(int x) { log += "statC:" + (x * 100) + ";"; return x * 100; }'),
    },
    probe: 'DiffTest.DeclStaticThunkFromOldDelegate.Hub.Run()',
  },
  {
    // C3: Bản vá 1 đổi void Spawn() -> bool Spawn() (sinh slot nối thế hệ), bản vá 2 đổi lại void Spawn() làm mất slot cũ -> biên dịch đủ
    name: 'DeclChainSlotVanishedRefused', line: 17, wantHot: false,
    wantReason: /previously hot-patched signature/i,
    files: {
      'DeclChainVanished.cs': ns('DeclChainSlotVanishedRefused', `
    public class VanishHost
    {
        public UnityEngine.Events.UnityEvent onClick = new UnityEngine.Events.UnityEvent();
        public string log = "";
        public void Bind() { onClick.AddListener(() => { Spawn(); }); }
        public void Spawn() { log += "A;"; }
    }
    public static class VanishHub
    {
        public static VanishHost H1;
        public static VanishHost H2;
        public static void Setup() { H1 = new VanishHost(); H1.Bind(); H2 = null; }
        public static void EnableSecond() { H2 = new VanishHost(); H2.Bind(); }
        public static string Run()
        {
            H1.log = "";
            H1.onClick.Invoke();
            string s2 = "none";
            if (H2 != null) { H2.log = ""; H2.onClick.Invoke(); s2 = H2.log; }
            return H1.log + "|" + s2;
        }
    }`),
    },
    setup: 'DiffTest.DeclChainSlotVanishedRefused.VanishHub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'DeclChainVanished.cs': (t) => t.replace('public void Spawn() { log += "A;"; }', 'public bool Spawn() { log += "B;"; return true; }'),
        },
        after: 'DiffTest.DeclChainSlotVanishedRefused.VanishHub.EnableSecond(); return 1;',
      },
      {
        edits: {
          'DeclChainVanished.cs': (t) => t.replace('public bool Spawn() { log += "B;"; return true; }', 'public void Spawn() { log += "C;"; }'),
        },
      },
    ],
    probe: 'DiffTest.DeclChainSlotVanishedRefused.VanishHub.Run()',
  },
  {
    // C2 ví dụ 1: int Spawn() -> void Spawn() (không thunk được), cùng lượt sửa OnEnable giữ nguyên chữ lambda () => Spawn() -> detour lambda chạy thân mới
    name: 'DeclNonThunkEditedHostSameLambda', line: 17,
    files: {
      'DeclSameLambdaC2.cs': ns('DeclNonThunkEditedHostSameLambda', `
    public class PanelC2
    {
        public UnityEngine.Events.UnityEvent onClick = new UnityEngine.Events.UnityEvent();
        public string log = "";
        public int Spawn() { log += "old;"; return 1; }
        public void OnEnable()
        {
            onClick.AddListener(() => Spawn());
            int n = Spawn();
        }
    }
    public static class HubC2
    {
        public static PanelC2 P;
        public static void Setup() { P = new PanelC2(); P.OnEnable(); }
        public static string Click() { P.log = ""; P.onClick.Invoke(); return P.log; }
    }`),
    },
    setup: 'DiffTest.DeclNonThunkEditedHostSameLambda.HubC2.Setup(); return 1;',
    edits: {
      'DeclSameLambdaC2.cs': (t) => t
        .replace('public int Spawn() { log += "old;"; return 1; }', 'public void Spawn() { log += "new;"; }')
        .replace('int n = Spawn();', 'Spawn();'),
    },
    probe: 'DiffTest.DeclNonThunkEditedHostSameLambda.HubC2.Click()',
  },
  {
    // C2 ví dụ 2 + L2 ý 3: Move(int dx, int dy) -> Move(int dy, int dx), OnEnable đã sửa giữ nguyên () => Move(dx: 1, dy: 2), rồi sửa thân Move thêm lần nữa
    name: 'ParamSwapEditedHostSameLambda', line: 17,
    files: {
      'ParamSwapSameLam.cs': ns('ParamSwapEditedHostSameLambda', `
    public class MoverC2
    {
        public UnityEngine.Events.UnityEvent onClick = new UnityEngine.Events.UnityEvent();
        public string log = "";
        public void Move(int dx, int dy) { log += "v0:" + dx + "," + dy + ";"; }
        public void OnEnable()
        {
            onClick.AddListener(() => Move(dx: 1, dy: 2));
            Move(10, 20);
        }
    }
    public static class MoverHub
    {
        public static MoverC2 M;
        public static void Setup() { M = new MoverC2(); M.OnEnable(); }
        public static string Click() { M.log = ""; M.onClick.Invoke(); return M.log; }
    }`),
    },
    setup: 'DiffTest.ParamSwapEditedHostSameLambda.MoverHub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'ParamSwapSameLam.cs': (t) => t
            .replace('public void Move(int dx, int dy) { log += "v0:" + dx + "," + dy + ";"; }', 'public void Move(int dy, int dx) { log += "v1:" + dx + "," + dy + ";"; }')
            .replace('Move(10, 20);', 'Move(20, 10);'),
        },
      },
      {
        edits: {
          'ParamSwapSameLam.cs': (t) => t.replace('log += "v1:"', 'log += "v2:"'),
        },
      },
    ],
    probe: 'DiffTest.ParamSwapEditedHostSameLambda.MoverHub.Click()',
  },
  {
    // L2 ý 1: Đổi tên tham số Log(int x) -> Log(int value) làm lời gọi chưa sửa Log(x: 1) chuyển sang overload Log(int x, int y = 5)
    name: 'ParamRenameShiftsOverload', line: 17,
    files: {
      'ParamShiftOv.cs': ns('ParamRenameShiftsOverload', `
    public static class ShiftLogger
    {
        public static string Log(int x) => "one:" + x;
        public static string Log(int x, int y = 5) => "two:" + x + "," + y;
    }
    public static class UneditedShiftCaller
    {
        public static string Run() => ShiftLogger.Log(x: 1);
    }`),
    },
    edits: {
      'ParamShiftOv.cs': (t) => t.replace('public static string Log(int x) => "one:" + x;', 'public static string Log(int value) => "one:" + value;'),
    },
    probe: 'DiffTest.ParamRenameShiftsOverload.UneditedShiftCaller.Run()',
  },
  {
    // L2 ý 2: base.Step(a: 3, b: 9) và biểu thức khởi tạo của field / auto-property mới gọi hàm đổi thứ tự tên tham số
    name: 'ParamSwapBaseAndNewFieldInit', line: 17,
    files: {
      'ParamSwapBaseInit.cs': ns('ParamSwapBaseAndNewFieldInit', `
    public class BaseStep
    {
        public int Step(int a, int b) => a * 10 + b;
        public static int Calc(int a, int b) => a * 10 + b;
    }
    public class SubStep : BaseStep
    {
        public int RunBase() => base.Step(a: 3, b: 9);
        public static string Run() => new SubStep().RunBase().ToString();
    }`),
    },
    edits: {
      'ParamSwapBaseInit.cs': (t) => t
        .replace('public int Step(int a, int b) => a * 10 + b;', 'public int Step(int b, int a) => a * 100 + b;')
        .replace('public static int Calc(int a, int b) => a * 10 + b;', 'public static int Calc(int b, int a) => a * 100 + b;')
        .replace('public int RunBase() => base.Step(a: 3, b: 9);',
                 'public int addedField = Calc(a: 2, b: 8);\n        public int AddedProp { get; set; } = Calc(a: 4, b: 7);\n        public int RunBase() => base.Step(a: 3, b: 9);')
        .replace('public static string Run() => new SubStep().RunBase().ToString();',
                 'public static string Run() { var s = new SubStep(); return s.RunBase() + "|" + s.addedField + "|" + s.AddedProp; }'),
    },
    probe: 'DiffTest.ParamSwapBaseAndNewFieldInit.SubStep.Run()',
  },
  {
    // Thunk với tham số ref / out, enum ẩn (internal) và params int[] gọi qua delegate tạo trước bản vá
    name: 'DeclThunkRefOutHiddenEnumParams', line: 17,
    files: {
      'DeclThunkComplex.cs': ns('DeclThunkRefOutHiddenEnumParams', `
    internal enum WorkMode { Slow = 2, Fast = 5 }
    internal delegate void WorkDel(ref int acc, out int code, WorkMode mode, params int[] extra);
    public class ComplexWorker
    {
        internal void Exec(ref int acc, out int code, WorkMode mode, params int[] extra)
        {
            acc += 1;
            code = (int)mode;
        }
    }
    public static class ComplexHub
    {
        public static ComplexWorker W;
        internal static WorkDel PreDel;
        internal static void Forward(ref int a, out int c, WorkMode m, params int[] e) { W.Exec(ref a, out c, m, e); }
        public static void Setup() { W = new ComplexWorker(); PreDel = W.Exec; }
        public static string Run()
        {
            int acc = 10;
            int code1, code2;
            PreDel(ref acc, out code1, WorkMode.Fast, 3, 4);
            Forward(ref acc, out code2, WorkMode.Slow, 6);
            return acc + "|" + code1 + "|" + code2;
        }
    }`),
    },
    setup: 'DiffTest.DeclThunkRefOutHiddenEnumParams.ComplexHub.Setup(); return 1;',
    edits: {
      'DeclThunkComplex.cs': (t) => t
        .replace(
          `internal void Exec(ref int acc, out int code, WorkMode mode, params int[] extra)
        {
            acc += 1;
            code = (int)mode;
        }`,
          `internal bool Exec(ref int acc, out int code, WorkMode mode, params int[] extra)
        {
            int sum = 0;
            for (int i = 0; i < extra.Length; i++) sum += extra[i];
            acc += sum * (int)mode;
            code = (int)mode * 10 + extra.Length;
            return true;
        }`,
        )
        .replace('PreDel = W.Exec;', 'PreDel = Forward;'),
    },
    probe: 'DiffTest.DeclThunkRefOutHiddenEnumParams.ComplexHub.Run()',
  },
  {
    // Chỗ gọi hàm đổi khai báo không thunk được nằm trong hàm async chưa sửa -> biên dịch đủ
    name: 'DeclNonThunkUneditedAsyncRefused', line: 17, wantHot: false,
    wantReason: /unedited async \/ iterator/i,
    files: {
      'DeclNonThunkAsync.cs': ns('DeclNonThunkUneditedAsyncRefused', `
    public class AsyncCallerBox
    {
        public int Fetch() => 4;
        public async System.Threading.Tasks.Task<string> ReadAsync()
        {
            await System.Threading.Tasks.Task.CompletedTask;
            return Fetch().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        public static string Run() => new AsyncCallerBox().ReadAsync().GetAwaiter().GetResult();
    }`),
    },
    edits: {
      'DeclNonThunkAsync.cs': (t) => t.replace('public int Fetch() => 4;', 'public double Fetch() => 4.5;'),
    },
    probe: 'DiffTest.DeclNonThunkUneditedAsyncRefused.AsyncCallerBox.Run()',
  },
  {
    // Chỗ gọi hàm đổi khai báo không thunk được nằm trong hàm cục bộ (local function) chưa sửa -> biên dịch đủ
    name: 'DeclNonThunkUneditedLocalFnRefused', line: 17, wantHot: false,
    wantReason: /unedited lambda \/ local function/i,
    files: {
      'DeclNonThunkLocalFn.cs': ns('DeclNonThunkUneditedLocalFnRefused', `
    public class LocalFnBox
    {
        public Func<string> Del;
        public int Fetch() => 6;
        public void Bind()
        {
            string LocalRead() => Fetch().ToString(System.Globalization.CultureInfo.InvariantCulture);
            Del = LocalRead;
        }
    }
    public static class LocalFnHub
    {
        public static LocalFnBox B;
        public static void Setup() { B = new LocalFnBox(); B.Bind(); }
        public static string Run() => B.Del();
    }`),
    },
    setup: 'DiffTest.DeclNonThunkUneditedLocalFnRefused.LocalFnHub.Setup(); return 1;',
    edits: {
      'DeclNonThunkLocalFn.cs': (t) => t.replace('public int Fetch() => 6;', 'public double Fetch() => 6.25;'),
    },
    probe: 'DiffTest.DeclNonThunkUneditedLocalFnRefused.LocalFnHub.Run()',
  },
  {
    // Đường quét method group trong bản mốc (SigChange.cs ~157): bản sửa đã xóa chỗ lấy delegate nhưng delegate cũ từ Setup vẫn còn giữ hàm cũ -> biên dịch đủ
    name: 'DeclNonThunkOldMethodGroupRemovedRefused', line: 17, wantHot: false,
    wantReason: /used as a delegate \(method group\)/i,
    files: {
      'DeclOldMgRemoved.cs': ns('DeclNonThunkOldMethodGroupRemovedRefused', `
    public class OldMgBox
    {
        public string log = "";
        public int Calc() { log += "old;"; return 7; }
        public void Bind() { OldMgHub.Saved = (Func<int>)Calc; }
    }
    public static class OldMgHub
    {
        public static OldMgBox B;
        public static Delegate Saved;
        public static void Setup() { B = new OldMgBox(); B.Bind(); }
        public static string Run()
        {
            B.log = "";
            if (Saved is Func<int> f) B.log += "del:" + f() + ";";
            else B.log += "cleared;";
            return B.log;
        }
    }`),
    },
    setup: 'DiffTest.DeclNonThunkOldMethodGroupRemovedRefused.OldMgHub.Setup(); return 1;',
    edits: {
      'DeclOldMgRemoved.cs': (t) => t
        .replace('public int Calc() { log += "old;"; return 7; }', 'public string Calc() { log += "new;"; return "ok;"; }')
        .replace('public void Bind() { OldMgHub.Saved = (Func<int>)Calc; }', 'public void Bind() { OldMgHub.Saved = null; string s = Calc(); log += s; }'),
    },
    probe: 'DiffTest.DeclNonThunkOldMethodGroupRemovedRefused.OldMgHub.Run()',
  },
  {
    // Thêm mới callback Editor (CreateGUI trên EditorWindow / OnPostprocessTexture trên AssetPostprocessor) đi qua Messages.CheckMessage -> biên dịch đủ
    name: 'EditorCallbackAddedOnEditorTypesRefused', line: 17, wantHot: false,
    wantReason: /Unity Editor caches this callback/i,
    files: {
      'EditorCbAsm/UnityLab.DiffTest.EditorCb.asmdef': '{\n  "name": "UnityLab.DiffTest.EditorCb",\n  "includePlatforms": ["Editor"],\n  "autoReferenced": true\n}\n',
      'EditorCbAsm/EditorCbTypes.cs': `// difftest (deleted after the run)
using UnityEngine;
using UnityEditor;
namespace DiffTest.EditorCallbackAddedOnEditorTypesRefused
{
    public class ToolWin : EditorWindow
    {
        public static int count = 1;
    }
    public class TexProc : AssetPostprocessor
    {
        public static int post = 2;
    }
    public static class EditorCbProbe
    {
        public static string Run()
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            return (typeof(ToolWin).GetMethod("CreateGUI", flags) != null) + "|" + (typeof(TexProc).GetMethod("OnPostprocessTexture", flags) != null);
        }
    }
}
`,
    },
    edits: {
      'EditorCbAsm/EditorCbTypes.cs': (t) => t
        .replace('public static int count = 1;', 'public static int count = 1;\n        public void CreateGUI() { count += 10; }')
        .replace('public static int post = 2;', 'public static int post = 2;\n        void OnPostprocessTexture(Texture2D tex) { post += 20; }'),
    },
    probe: 'DiffTest.EditorCallbackAddedOnEditorTypesRefused.EditorCbProbe.Run()',
  },
  {
    // M1 mở rộng: Chuyển hàm sang file partial mới có cùng chữ ký CLR nhưng khác using làm đổi gắn kết thân (extension method / alias) -> biên dịch đủ
    name: 'PartialMoveBodyBindingChangedRefused', line: 17, wantHot: false,
    wantReason: /moved .* binds to/i,
    files: {
      'MoveBodyBind/ExtA.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
namespace DiffTest.PartialMoveBodyBindingChangedRefused.ExtA
{
    public static class ListOps { public static int PickFirst(this List<int> xs) => xs[0] + 1; }
}
namespace DiffTest.PartialMoveBodyBindingChangedRefused.ExtB
{
    public static class ListOps { public static int PickFirst(this List<int> xs) => xs[0] + 100; }
}
`,
      'MoveBodyBind/Hero.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using DiffTest.PartialMoveBodyBindingChangedRefused.ExtA;
namespace DiffTest.PartialMoveBodyBindingChangedRefused
{
    public class Hero
    {
        public int Compute(List<int> xs) => xs.PickFirst();
        public static string Run() => new Hero().Compute(new List<int> { 5 }).ToString();
    }
}
`,
    },
    edits: {
      'MoveBodyBind/Hero.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using DiffTest.PartialMoveBodyBindingChangedRefused.ExtA;
namespace DiffTest.PartialMoveBodyBindingChangedRefused
{
    public partial class Hero
    {
        public static string Run() => new Hero().Compute(new List<int> { 5 }).ToString();
    }
}
`,
      'MoveBodyBind/Hero.Extra.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using DiffTest.PartialMoveBodyBindingChangedRefused.ExtB;
namespace DiffTest.PartialMoveBodyBindingChangedRefused
{
    public partial class Hero
    {
        public int Compute(List<int> xs) => xs.PickFirst();
    }
}
`,
    },
    probe: 'DiffTest.PartialMoveBodyBindingChangedRefused.Hero.Run()',
  },
  {
    // M1 mở rộng: Chuyển hàm dùng [CallerFilePath] / [CallerLineNumber] sang file partial mới -> biên dịch đủ
    name: 'PartialMoveCallerInfoRefused', line: 17, wantHot: false,
    wantReason: /CallerFilePath.*CallerLineNumber/i,
    files: {
      'MoveCallerInfo/Hero.cs': `// difftest (deleted after the run)
using System.IO;
using System.Runtime.CompilerServices;
namespace DiffTest.PartialMoveCallerInfoRefused
{
    public class Hero
    {
        static string Stamp([CallerFilePath] string file = "", [CallerLineNumber] int line = 0) => Path.GetFileName(file) + ":" + line;
        public string Where() => Stamp();
        public static string Run() => new Hero().Where();
    }
}
`,
    },
    edits: {
      'MoveCallerInfo/Hero.cs': `// difftest (deleted after the run)
using System.IO;
using System.Runtime.CompilerServices;
namespace DiffTest.PartialMoveCallerInfoRefused
{
    public partial class Hero
    {
        static string Stamp([CallerFilePath] string file = "", [CallerLineNumber] int line = 0) => Path.GetFileName(file) + ":" + line;
        public static string Run() => new Hero().Where();
    }
}
`,
      'MoveCallerInfo/Hero.Extra.cs': `// difftest (deleted after the run)
using System.IO;
using System.Runtime.CompilerServices;
namespace DiffTest.PartialMoveCallerInfoRefused
{
    public partial class Hero
    {
        public string Where() => Stamp();
    }
}
`,
    },
    probe: 'DiffTest.PartialMoveCallerInfoRefused.Hero.Run()',
  },
  {
    // M1 mở rộng: Chuyển field có biểu thức khởi tạo sang file partial mới (làm đổi thứ tự chạy initializer giữa các file) -> biên dịch đủ
    name: 'PartialMoveFieldInitRefused', line: 17, wantHot: false,
    wantReason: /moved .* with an initializer/i,
    files: {
      'MoveFieldInit/Hero.cs': ns('PartialMoveFieldInitRefused', `
    public class Hero
    {
        static int seq;
        static int Next() => ++seq;
        public int first = Next();
        public int second = Next();
        public static string Run() { seq = 0; var h = new Hero(); return h.first + "|" + h.second; }
    }`),
    },
    edits: {
      'MoveFieldInit/Hero.cs': ns('PartialMoveFieldInitRefused', `
    public partial class Hero
    {
        static int seq;
        static int Next() => ++seq;
        public int second = Next();
        public static string Run() { seq = 0; var h = new Hero(); return h.first + "|" + h.second; }
    }`),
      'MoveFieldInit/Hero.Extra.cs': ns('PartialMoveFieldInitRefused', `
    public partial class Hero
    {
        public int first = Next();
    }`),
    },
    probe: 'DiffTest.PartialMoveFieldInitRefused.Hero.Run()',
  },
  {
    // M1 mở rộng: Chuyển constructor sang file partial mới trong khi phần gốc vẫn có field initializer -> biên dịch đủ
    name: 'PartialMoveCtorAcrossInitsRefused', line: 17, wantHot: false,
    wantReason: /moved constructor .* across partial files/i,
    files: {
      'MoveCtorInit/Hero.cs': ns('PartialMoveCtorAcrossInitsRefused', `
    public class Hero
    {
        public int x = 5;
        public int y;
        public Hero() { y = x * 2; }
        public static string Run() { var h = new Hero(); return h.x + "|" + h.y; }
    }`),
    },
    edits: {
      'MoveCtorInit/Hero.cs': ns('PartialMoveCtorAcrossInitsRefused', `
    public partial class Hero
    {
        public int x = 5;
        public int y;
        public static string Run() { var h = new Hero(); return h.x + "|" + h.y; }
    }`),
      'MoveCtorInit/Hero.Extra.cs': ns('PartialMoveCtorAcrossInitsRefused', `
    public partial class Hero
    {
        public Hero() { y = x * 2; }
    }`),
    },
    probe: 'DiffTest.PartialMoveCtorAcrossInitsRefused.Hero.Run()',
  },
  {
    // L1: Event dạng field chuyển sang file partial mới chỉ có using System (Object từ UnityEngine.Object thành System.Object) -> biên dịch đủ
    name: 'PartialMoveFieldLikeEventUsingsRefused', line: 17, wantHot: false,
    wantReason: /moved event .* signature/i,
    files: {
      'MoveEventUsing/Hero.cs': `// difftest (deleted after the run)
using UnityEngine;
namespace DiffTest.PartialMoveFieldLikeEventUsingsRefused
{
    public class Hero
    {
        public event System.Action<Object> Hit;
        public void Fire(Object o) => Hit?.Invoke(o);
    }
    public static class EventProbe
    {
        public static string Run()
        {
            var go = new GameObject("DeadEventObj");
            Object.DestroyImmediate(go);
            string res = "";
            var h = new Hero();
            h.Hit += o => res = (o == null).ToString();
            h.Fire(go);
            return res;
        }
    }
}
`,
    },
    edits: {
      'MoveEventUsing/Hero.cs': `// difftest (deleted after the run)
using UnityEngine;
namespace DiffTest.PartialMoveFieldLikeEventUsingsRefused
{
    public partial class Hero
    {
        public void Fire(Object o) => Hit?.Invoke(o);
    }
    public static class EventProbe
    {
        public static string Run()
        {
            var go = new GameObject("DeadEventObj");
            Object.DestroyImmediate(go);
            string res = "";
            var h = new Hero();
            h.Hit += o => res = (o == null).ToString();
            h.Fire(go);
            return res;
        }
    }
}
`,
      'MoveEventUsing/Hero.Extra.cs': `// difftest (deleted after the run)
using System;
namespace DiffTest.PartialMoveFieldLikeEventUsingsRefused
{
    public partial class Hero
    {
        public event System.Action<Object> Hit;
    }
}
`,
    },
    probe: 'DiffTest.PartialMoveFieldLikeEventUsingsRefused.EventProbe.Run()',
  },
  {
    // C4 (vá nóng): Chỉ đổi dòng using đầu file làm thân hàm xs.First() gắn sang extension cụ thể hơn trên List<int> (không được trả nochange)
    name: 'UsingOnlyChangeRebindsBodyHot', line: 17,
    files: {
      'UsingOnlyHot/ListSpecialExt.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
namespace DiffTest.UsingOnlyChangeRebindsBodyHot.Special
{
    public static class ListSpecialExt
    {
        public static int First(this List<int> xs) => xs[0] * 100;
    }
}
`,
      'UsingOnlyHot/Runner.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using System.Linq;
namespace DiffTest.UsingOnlyChangeRebindsBodyHot
{
    public static class Runner
    {
        public static string Run()
        {
            var xs = new List<int> { 3, 4 };
            return xs.First().ToString();
        }
    }
}
`,
    },
    edits: {
      'UsingOnlyHot/Runner.cs': (t) => t.replace(
        'using System.Linq;',
        'using System.Linq;\nusing DiffTest.UsingOnlyChangeRebindsBodyHot.Special;',
      ),
    },
    probe: 'DiffTest.UsingOnlyChangeRebindsBodyHot.Runner.Run()',
  },
  {
    // C4 (từ chối): Chỉ đổi dòng using đầu file Hero.cs (using UnityEngine -> using System + alias MonoBehaviour) làm đổi chữ ký Gone(Object) -> biên dịch đủ
    name: 'UsingOnlyChangeRebindsSigRefused', line: 17, wantHot: false,
    wantReason: /changed using .* declaration/i,
    files: {
      'UsingOnlySig/Hero.cs': `// difftest (deleted after the run)
using UnityEngine;
namespace DiffTest.UsingOnlyChangeRebindsSigRefused
{
    public class Hero : MonoBehaviour
    {
        public bool Gone(Object o) => o == null;
    }
}
`,
      'UsingOnlySig/Caller.cs': `// difftest (deleted after the run)
using UnityEngine;
namespace DiffTest.UsingOnlyChangeRebindsSigRefused
{
    public static class Caller
    {
        public static string Run()
        {
            var hostGo = new GameObject("HeroHost");
            var deadGo = new GameObject("DeadArg");
            try
            {
                var h = hostGo.AddComponent<Hero>();
                Object.DestroyImmediate(deadGo);
                return h.Gone(deadGo).ToString();
            }
            finally
            {
                if ((object)hostGo != null && hostGo != null) Object.DestroyImmediate(hostGo);
            }
        }
    }
}
`,
    },
    edits: {
      'UsingOnlySig/Hero.cs': (t) => t.replace(
        'using UnityEngine;',
        'using System;\nusing MonoBehaviour = UnityEngine.MonoBehaviour;',
      ),
    },
    probe: 'DiffTest.UsingOnlyChangeRebindsSigRefused.Caller.Run()',
  },
  {
    // C5: Tạo method group của hàm instance thường mới trên receiver null phải ném đúng System.ArgumentException ngay lúc đăng ký (không thêm listener)
    name: 'AddedInstMethodGroupNullReceiverThrows', line: 17,
    files: {
      'InstNullRecv.cs': ns('AddedInstMethodGroupNullReceiverThrows', `
    public class TargetBox
    {
        public string log = "";
        public void Existing() { log += "old;"; }
    }
    public static class NullRecvProbe
    {
        public static string Run() => "init";
    }`),
    },
    edits: {
      'InstNullRecv.cs': (t) => t
        .replace('public void Existing() { log += "old;"; }',
                 'public void Existing() { log += "old;"; }\n        public void NewHandler() { log += "handled;"; }')
        .replace('public static string Run() => "init";',
          `public static string Run()
        {
            var ev = new UnityEngine.Events.UnityEvent();
            var steps = "";
            TargetBox nullTarget = null;
            try
            {
                ev.AddListener(nullTarget.NewHandler);
                steps += "registered-null;";
            }
            catch (Exception ex)
            {
                steps += ex.GetType().FullName + ";";
            }
            ev.Invoke();
            steps += "after-empty-invoke;";
            var live = new TargetBox();
            ev.AddListener(live.NewHandler);
            ev.Invoke();
            return steps + live.log;
        }`),
    },
    probe: 'DiffTest.AddedInstMethodGroupNullReceiverThrows.NullRecvProbe.Run()',
  },
  {
    // Chiều "thôi khớp interface" qua new: Mid.Tick đổi int -> void nên Leaf : Mid, ITick quay về dùng Base.Tick -> biên dịch đủ
    name: 'DerivedInterfaceUnbindViaNewRefused', line: 17, wantHot: false,
    wantReason: /implements interface member/i,
    files: {
      'DerivedIfaceUnbind.cs': ns('DerivedInterfaceUnbindViaNewRefused', `
    public interface ITick { int Tick(); }
    public class Base { public int Tick() => 1; }
    public class Mid : Base { public new int Tick() => 9; }
    public class Leaf : Mid, ITick { }
    public static class UseLeafUnbind
    {
        public static string Run() => ((ITick)new Leaf()).Tick().ToString();
    }`),
    },
    edits: {
      'DerivedIfaceUnbind.cs': (t) => t.replace('public new int Tick() => 9;', 'public new void Tick() { }'),
    },
    probe: 'DiffTest.DerivedInterfaceUnbindViaNewRefused.UseLeafUnbind.Run()',
  },
  {
    // Nhỏ 6 + REVIEW-3: Chuỗi 3 assembly DerivCore -> DerivMid -> DerivSub (Leaf2 : LeafBase, IUpdatable không nhắc MidLayer hay StepVal; phép thử đặt trong eval)
    name: 'DerivedInterfaceCrossAsmViaNewRefused', line: 17, wantHot: false,
    wantReason: /implements interface member/i,
    files: {
      'DerivCrossCore/UnityLab.DiffTest.DerivCore.asmdef': '{\n  "name": "UnityLab.DiffTest.DerivCore",\n  "autoReferenced": true\n}\n',
      'DerivCrossCore/DerivCore.cs': ns('DerivedInterfaceCrossAsmViaNewRefused', `
    public interface IUpdatable { int StepVal(); }
    public class RootBase { public int StepVal() => 1; }
    public class MidLayer : RootBase { public new void StepVal() { } }`),
      'DerivCrossMid/UnityLab.DiffTest.DerivMid.asmdef': '{\n  "name": "UnityLab.DiffTest.DerivMid",\n  "references": ["UnityLab.DiffTest.DerivCore"],\n  "autoReferenced": true\n}\n',
      'DerivCrossMid/DerivMid.cs': ns('DerivedInterfaceCrossAsmViaNewRefused', `
    public class LeafBase : MidLayer { }`),
      'DerivCrossSub/UnityLab.DiffTest.DerivSub.asmdef': '{\n  "name": "UnityLab.DiffTest.DerivSub",\n  "references": ["UnityLab.DiffTest.DerivCore", "UnityLab.DiffTest.DerivMid"],\n  "autoReferenced": true\n}\n',
      'DerivCrossSub/Leaf2Only.cs': ns('DerivedInterfaceCrossAsmViaNewRefused', `
    public class Leaf2 : LeafBase, IUpdatable { }`),
    },
    edits: {
      'DerivCrossCore/DerivCore.cs': (t) => t.replace('public new void StepVal() { }', 'public new int StepVal() => 42;'),
    },
    probe: '((DiffTest.DerivedInterfaceCrossAsmViaNewRefused.IUpdatable)new DiffTest.DerivedInterfaceCrossAsmViaNewRefused.Leaf2()).StepVal().ToString()',
  },
  {
    // L3: Hàm đổi khai báo có tham số out (không nối thế hệ được) giữ trong lambda ở bước 1 rồi sửa thân ở bước 2 (bỏ L3 sẽ ra 9 thay vì 99) -> biên dịch đủ
    name: 'DeclUnchainedOutParamInLambdaRefused', line: 17, wantHot: false,
    wantReason: /cannot be generation-chained/i,
    files: {
      'DeclUnchainedOut.cs': ns('DeclUnchainedOutParamInLambdaRefused', `
    public class OutBox
    {
        public void TryGet(out int v) { v = 3; }
        public void Capture() { OutHub.Saved = () => { TryGet(out var x); return x; }; }
    }
    public static class OutHub
    {
        public static OutBox B;
        public static Func<int> Saved;
        public static void Setup() { B = new OutBox(); Saved = null; }
        public static void CaptureNow() { B.Capture(); }
        public static string Run() => Saved != null ? Saved().ToString() : "none";
    }`),
    },
    setup: 'DiffTest.DeclUnchainedOutParamInLambdaRefused.OutHub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'DeclUnchainedOut.cs': (t) => t.replace('public void TryGet(out int v) { v = 3; }', 'public bool TryGet(out int v) { v = 9; return true; }'),
        },
        after: 'DiffTest.DeclUnchainedOutParamInLambdaRefused.OutHub.CaptureNow(); return 1;',
      },
      {
        edits: {
          'DeclUnchainedOut.cs': (t) => t.replace('v = 9;', 'v = 99;'),
        },
      },
    ],
    probe: 'DiffTest.DeclUnchainedOutParamInLambdaRefused.OutHub.Run()',
  },
  {
    // L4a + E1: Đổi khai báo không thunk được của hàm OnFire trên MonoBehaviour khi có PlayerInput (SendMessages) + action Fire trong .inputactions -> biên dịch đủ
    name: 'DeclNonThunkMonoOnActionRefused', line: 17, wantHot: false,
    wantReason: /PlayerInput.*Fire/i,
    files: {
      'MonoOnFire/DeclMonoOnFire.cs': ns('DeclNonThunkMonoOnActionRefused', `
    public class Shooter : UnityEngine.MonoBehaviour
    {
        public int shots;
        int OnFire(int power) { shots += power; return shots; }
        public void TriggerLocal() { OnFire(2); }
    }
    public static class ShooterProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("ShooterGo");
            try
            {
                var s = go.AddComponent<Shooter>();
                s.TriggerLocal();
                return s.shots.ToString();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }`),
    },
    edits: {
      'MonoOnFire/DeclMonoOnFire.cs': (t) => t
        .replace('int OnFire(int power) { shots += power; return shots; }', 'void OnFire(int power) { shots += power * 10; }'),
      'MonoOnFire/ShooterInput.prefab': `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100000
GameObject:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  serializedVersion: 6
  m_Component:
  - component: {fileID: 400000}
  - component: {fileID: 11400000}
  m_Layer: 0
  m_Name: ShooterInput
  m_TagString: Untagged
  m_Icon: {fileID: 0}
  m_NavMeshLayer: 0
  m_StaticEditorFlags: 0
  m_IsActive: 1
--- !u!4 &400000
Transform:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 100000}
  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}
  m_LocalPosition: {x: 0, y: 0, z: 0}
  m_LocalScale: {x: 1, y: 1, z: 1}
  m_Children: []
  m_Father: {fileID: 0}
  m_RootOrder: 0
  m_LocalEulerAnglesHint: {x: 0, y: 0, z: 0}
--- !u!114 &11400000
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 100000}
  m_Enabled: 1
  m_EditorHideFlags: 0
  m_Script: {fileID: 0}
  m_Name: 
  m_EditorClassIdentifier: 
  m_Actions: {fileID: -944628639613478452, guid: 22222222333344445555666677778888, type: 3}
  m_NotificationBehavior: 0
  m_DefaultActionMap: Gameplay
`,
      'MonoOnFire/Controls.inputactions.meta': `fileFormatVersion: 2
guid: 22222222333344445555666677778888
`,
      'MonoOnFire/Controls.inputactions': `{
  "name": "Controls",
  "maps": [
    {
      "name": "Gameplay",
      "id": "11111111-1111-1111-1111-111111111111",
      "actions": [
        {
          "name": "Fire",
          "type": "Button",
          "id": "22222222-2222-2222-2222-222222222222",
          "expectedControlType": "Button"
        }
      ],
      "bindings": []
    }
  ],
  "controlSchemes": []
}
`,
    },
    probe: 'DiffTest.DeclNonThunkMonoOnActionRefused.ShooterProbe.Run()',
  },
  {
    // L4b: Đổi khai báo không thunk được của hàm private trên MonoBehaviour có tên trong Rig.obj.meta (kèm Rig.obj thật) -> biên dịch đủ
    name: 'DeclNonThunkAnimAssetRefused', line: 17, wantHot: false,
    wantReason: /Rig\.obj\.meta.*AnimationEvent/i,
    files: {
      'AnimAssetCb/AnimActor.cs': ns('DeclNonThunkAnimAssetRefused', `
    public class AnimActor : UnityEngine.MonoBehaviour
    {
        public int hits;
        int HitFbxFrame() { hits += 1; return hits; }
        public void StepFrame() { HitFbxFrame(); }
    }
    public static class AnimActorProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("AnimActorGo");
            try
            {
                var a = go.AddComponent<AnimActor>();
                a.StepFrame();
                return a.hits.ToString();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }`),
    },
    edits: {
      'AnimAssetCb/AnimActor.cs': (t) => t.replace('int HitFbxFrame() { hits += 1; return hits; }', 'void HitFbxFrame() { hits += 5; }'),
      'AnimAssetCb/Rig.obj': 'v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n',
      'AnimAssetCb/Rig.obj.meta': `fileFormatVersion: 2
guid: 9a8b7c6d5e4f3a2b1c0d9e8f7a6b5c4d
ModelImporter:
  animations:
    clipAnimations:
    - name: Attack
      events:
      - time: 0.25
        functionName: HitFbxFrame
        data: 
        objectReferenceParameter: {fileID: 0}
        floatParameter: 0
        intParameter: 0
        messageOptions: 0
`,
    },
    probe: 'DiffTest.DeclNonThunkAnimAssetRefused.AnimActorProbe.Run()',
  },
  {
    // L4c: Hàm private trên MonoBehaviour có tên trong .anim (functionName) và .controller -> biên dịch đủ
    name: 'DeclNonThunkPrivateAnimClipRefused', line: 17, wantHot: false,
    wantReason: /Attack\.anim.*AnimationEvent/i,
    files: {
      'AnimClipCb/ClipActor.cs': ns('DeclNonThunkPrivateAnimClipRefused', `
    public class ClipActor : UnityEngine.MonoBehaviour
    {
        public int count;
        int PrivateClipHit() { count += 1; return count; }
        public void Trigger() { PrivateClipHit(); }
    }
    public static class ClipProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("ClipActorGo");
            try { var c = go.AddComponent<ClipActor>(); c.Trigger(); return c.count.ToString(); }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }`),
    },
    edits: {
      'AnimClipCb/ClipActor.cs': (t) => t.replace('int PrivateClipHit() { count += 1; return count; }', 'void PrivateClipHit() { count += 7; }'),
      'AnimClipCb/Attack.anim': `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!74 &7400000
AnimationClip:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_Name: Attack
  serializedVersion: 6
  m_Legacy: 0
  m_Compressed: 0
  m_UseHighQualityCurve: 1
  m_RotationCurves: []
  m_CompressedRotationCurves: []
  m_EulerCurves: []
  m_PositionCurves: []
  m_ScaleCurves: []
  m_FloatCurves: []
  m_PPtrCurves: []
  m_SampleRate: 60
  m_WrapMode: 0
  m_Bounds:
    m_Center: {x: 0, y: 0, z: 0}
    m_Extent: {x: 0, y: 0, z: 0}
  m_ClipBindingConstant:
    genericBindings: []
    pptrCurveMapping: []
  m_AnimationClipSettings:
    serializedVersion: 2
    m_AdditiveReferencePoseClip: {fileID: 0}
    m_AdditiveReferencePoseTime: 0
    m_StartTime: 0
    m_StopTime: 1
    m_OrientationOffsetY: 0
    m_Level: 0
    m_CycleOffset: 0
    m_HasAdditiveReferencePose: 0
    m_LoopTime: 0
    m_LoopBlend: 0
    m_LoopBlendOrientation: 0
    m_LoopBlendPositionY: 0
    m_LoopBlendPositionXZ: 0
    m_KeepOriginalOrientation: 0
    m_KeepOriginalPositionY: 1
    m_KeepOriginalPositionXZ: 0
    m_HeightFromFeet: 0
    m_Mirror: 0
  m_EditorCurves: []
  m_EulerEditorCurves: []
  m_HasGenericRootTransform: 0
  m_HasMotionFloatCurves: 0
  m_Events:
  - time: 0.1
    functionName: PrivateClipHit
    data: 
    objectReferenceParameter: {fileID: 0}
    floatParameter: 0
    intParameter: 0
    messageOptions: 0
`,
    },
    probe: 'DiffTest.DeclNonThunkPrivateAnimClipRefused.ClipProbe.Run()',
  },
  {
    // L4d: Hàm private trên MonoBehaviour có tên m_MethodName trong .controller -> biên dịch đủ
    name: 'DeclNonThunkPrivateControllerRefused', line: 17, wantHot: false,
    wantReason: /State\.controller.*UnityEvent \/ AnimationEvent/i,
    files: {
      'AnimCtrlCb/CtrlActor.cs': ns('DeclNonThunkPrivateControllerRefused', `
    public class CtrlActor : UnityEngine.MonoBehaviour
    {
        public int count;
        int PrivateStateCall() { count += 2; return count; }
        public void Trigger() { PrivateStateCall(); }
    }
    public static class CtrlProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("CtrlActorGo");
            try { var c = go.AddComponent<CtrlActor>(); c.Trigger(); return c.count.ToString(); }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }`),
    },
    edits: {
      'AnimCtrlCb/CtrlActor.cs': (t) => t.replace('int PrivateStateCall() { count += 2; return count; }', 'void PrivateStateCall() { count += 9; }'),
      'AnimCtrlCb/State.controller': `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!91 &9100000
AnimatorController:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_Name: State
  serializedVersion: 5
  m_AnimatorParameters: []
  m_AnimatorLayers: []
  m_MethodName: PrivateStateCall
`,
    },
    probe: 'DiffTest.DeclNonThunkPrivateControllerRefused.CtrlProbe.Run()',
  },
  {
    // E1 (từ chối khi có SendMessage động): MonoBehaviour đổi không thunk được hàm OnJump trong khi code có SendMessage("On" + act) -> biên dịch đủ
    name: 'DeclNonThunkMonoDynamicSendMessageRefused', line: 17, wantHot: false,
    wantReason: /non-literal method name/i,
    files: {
      'MonoDynSend/UnityLab.DiffTest.MonoDynSend.asmdef': '{\n  "name": "UnityLab.DiffTest.MonoDynSend",\n  "autoReferenced": true\n}\n',
      'MonoDynSend/MonoDynSend.cs': ns('DeclNonThunkMonoDynamicSendMessageRefused', `
    public class Jumper : UnityEngine.MonoBehaviour
    {
        public int h;
        int OnJump() { h += 2; return h; }
        public void Dispatch(string act) { gameObject.SendMessage("On" + act, UnityEngine.SendMessageOptions.DontRequireReceiver); }
    }
    public static class JumperProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("JumpGo");
            try { var j = go.AddComponent<Jumper>(); j.Dispatch("Jump"); return j.h.ToString(); }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }`),
    },
    edits: {
      'MonoDynSend/MonoDynSend.cs': (t) => t.replace('int OnJump() { h += 2; return h; }', 'void OnJump() { h += 20; }'),
    },
    probe: 'DiffTest.DeclNonThunkMonoDynamicSendMessageRefused.JumperProbe.Run()',
  },
  {
    // E1 (ca đối chứng phải vá nóng): Đổi tên / xóa hàm OnPlayPressed, Once, Online trên MonoBehaviour & OnLoaded trên ScriptableObject khi không có bằng chứng gọi theo tên
    name: 'MonoOnCustomRenamedAndDeletedHot', line: 17,
    files: {
      'MenuButton.cs': ns('MonoOnCustomRenamedAndDeletedHot', `
    public class MenuButton : UnityEngine.MonoBehaviour
    {
        public int state;
        int OnPlayPressed() { state += 1; return state; }
        int Once() { state += 2; return state; }
        int Online() { state += 4; return state; }
        void OnUnusedHover() { state += 99; }
        public void Click()
        {
            new ChatBus().SendMessage("On" + "PlayPressed");
            gameObject.SendMessage("OnUnrelatedLiteral", UnityEngine.SendMessageOptions.DontRequireReceiver);
            OnPlayPressed();
            Once();
            Online();
        }
    }
    public class ChatBus
    {
        public void SendMessage(string dynamicChannel) { }
    }
    public class MenuData : UnityEngine.ScriptableObject
    {
        public int OnDataLoaded() => 5;
    }
    public static class MenuProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("MenuGo");
            var so = UnityEngine.ScriptableObject.CreateInstance<MenuData>();
            try
            {
                var m = go.AddComponent<MenuButton>();
                m.Click();
                return m.state + "|" + so.OnDataLoaded();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(so);
            }
        }
    }`),
    },
    edits: {
      'MenuButton.cs': (t) => t
        .replace('public int OnDataLoaded() => 5;', 'public string OnDataLoaded() => "ok";')
        .replace('int OnPlayPressed() { state += 1; return state; }', 'void OnPlayClicked() { state += 10; }')
        .replace('int Once() { state += 2; return state; }', 'void Once() { state += 20; }')
        .replace('int Online() { state += 4; return state; }', 'void Online() { state += 40; }')
        .replace('void OnUnusedHover() { state += 99; }', '')
        .replace('OnPlayPressed();', 'OnPlayClicked();'),
    },
    probe: 'DiffTest.MonoOnCustomRenamedAndDeletedHot.MenuProbe.Run()',
  },
  {
    // D1a: void Fire(int) -> static void Fire(int) + giữ Hub.Del = Fire, rồi hoàn tác đúng về bản mốc (slot static không chuyển tiếp sang hàm instance được) -> biên dịch đủ
    name: 'DeclRevertUnadaptableStaticSlotRefused', line: 17, wantHot: false,
    wantReason: /no compatible baseline method/i,
    files: {
      'RevertD1Static.cs': ns('DeclRevertUnadaptableStaticSlotRefused', `
    public class Weapon
    {
        public static string Log = "";
        public void Fire(int x) { Log += "A" + x + ";"; }
        public void Capture() { Hub.Del = Fire; }
    }
    public static class Hub
    {
        public static Weapon W;
        public static Action<int> Del;
        public static void Setup() { W = new Weapon(); Del = null; }
        public static string Run() { Weapon.Log = ""; if (Del != null) Del(5); return Weapon.Log; }
    }`),
    },
    setup: 'DiffTest.DeclRevertUnadaptableStaticSlotRefused.Hub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'RevertD1Static.cs': (t) => t.replace('public void Fire(int x) { Log += "A" + x + ";"; }', 'public static void Fire(int x) { Log += "B" + x + ";"; }'),
        },
        after: 'DiffTest.DeclRevertUnadaptableStaticSlotRefused.Hub.W.Capture(); return 1;',
      },
      {
        edits: {
          'RevertD1Static.cs': (t) => t.replace('public static void Fire(int x) { Log += "B" + x + ";"; }', 'public void Fire(int x) { Log += "A" + x + ";"; }'),
        },
      },
    ],
    probe: 'DiffTest.DeclRevertUnadaptableStaticSlotRefused.Hub.Run()',
  },
  {
    // D1b: int Score() -> long Score() + lambda giữ slot long, rồi hoàn tác về int Score() -> biên dịch đủ
    name: 'DeclRevertUnadaptableRetTypeRefused', line: 17, wantHot: false,
    wantReason: /return type.*baseline/i,
    files: {
      'RevertD1Ret.cs': ns('DeclRevertUnadaptableRetTypeRefused', `
    public class Scorer
    {
        public int bias = 0;
        public int tag = 1;
        public int Score() => 1;
        public void Capture() { tag = 1; Hub.Read = () => (bias + Score()).ToString(); }
    }
    public static class Hub
    {
        public static Scorer S;
        public static Func<string> Read;
        public static void Setup() { S = new Scorer(); Read = null; }
        public static string Run() => Read != null ? Read() : "none";
    }`),
    },
    setup: 'DiffTest.DeclRevertUnadaptableRetTypeRefused.Hub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'RevertD1Ret.cs': (t) => t
            .replace('public int Score() => 1;', 'public long Score() => 2L;')
            .replace('tag = 1; Hub.Read', 'tag = 2; Hub.Read'),
        },
        after: 'DiffTest.DeclRevertUnadaptableRetTypeRefused.Hub.S.Capture(); return 1;',
      },
      {
        edits: {
          'RevertD1Ret.cs': (t) => t
            .replace('public long Score() => 2L;', 'public int Score() => 1;')
            .replace('tag = 2; Hub.Read', 'tag = 1; Hub.Read'),
        },
      },
    ],
    probe: 'DiffTest.DeclRevertUnadaptableRetTypeRefused.Hub.Run()',
  },
  {
    // E4: void Spawn() -> bool Spawn() + wrapper dùng giá trị bool (!Spawn() cộng 999), rồi hoàn tác về void Spawn() -> không được trả default(bool), phải biên dịch đủ
    name: 'DeclRevertVoidTargetUsedBoolSlotRefused', line: 17, wantHot: false,
    wantReason: /return type.*baseline/i,
    files: {
      'RevertE4Bool.cs': ns('DeclRevertVoidTargetUsedBoolSlotRefused', `
    public class Spawner
    {
        public int count;
        public void Spawn() { count += 1; }
        public void Capture() { Hub.Act = () => { Spawn(); }; }
    }
    public static class Hub
    {
        public static Spawner S;
        public static Action Act;
        public static void Setup() { S = new Spawner(); Act = null; }
        public static string Run() { S.count = 0; if (Act != null) Act(); return S.count.ToString(); }
    }`),
    },
    setup: 'DiffTest.DeclRevertVoidTargetUsedBoolSlotSlot?.() ?? ""; DiffTest.DeclRevertVoidTargetUsedBoolSlotRefused.Hub.Setup(); return 1;'.replace('DiffTest.DeclRevertVoidTargetUsedBoolSlotSlot?.() ?? ""; ', ''),
    editSteps: [
      {
        edits: {
          'RevertE4Bool.cs': (t) => t
            .replace('public void Spawn() { count += 1; }', 'public bool Spawn() { count += 10; return true; }')
            .replace('public void Capture() { Hub.Act = () => { Spawn(); }; }', 'public void Capture() { Hub.Act = () => { if (!Spawn()) count += 999; }; }'),
        },
        after: 'DiffTest.DeclRevertVoidTargetUsedBoolSlotRefused.Hub.S.Capture(); return 1;',
      },
      {
        edits: {
          'RevertE4Bool.cs': (t) => t
            .replace('public bool Spawn() { count += 10; return true; }', 'public void Spawn() { count += 1; }')
            .replace('public void Capture() { Hub.Act = () => { if (!Spawn()) count += 999; }; }', 'public void Capture() { Hub.Act = () => { Spawn(); }; }'),
        },
      },
    ],
    probe: 'DiffTest.DeclRevertVoidTargetUsedBoolSlotRefused.Hub.Run()',
  },
  {
    // D1 hợp lệ + phát lại adapter ở bản vá sau: static int Ping(int) -> int Ping(int) + lambda, hoàn tác về static (vá nóng qua __LabAdapters), rồi sửa Helper() ở bản 3
    name: 'DeclRevertValidAdapterAndRepatchHot', line: 17,
    files: {
      'RevertValidAdapt.cs': ns('DeclRevertValidAdapterAndRepatchHot', `
    public class Signal
    {
        public static string Log = "";
        public int bias = 0;
        public int tag = 1;
        public static int Ping(int x) { Log += "S" + x + ";"; return x + 1; }
        public int Helper() => 10;
        public void Capture() { tag = 1; Hub.Fn = () => bias + Ping(3); }
    }
    public static class Hub
    {
        public static Signal S;
        public static Func<int> Fn;
        public static void Setup() { S = new Signal(); Fn = null; }
        public static string Run() { Signal.Log = ""; int v = Fn != null ? Fn() : -1; return Signal.Log + v + "|" + S.Helper(); }
    }`),
    },
    setup: 'DiffTest.DeclRevertValidAdapterAndRepatchHot.Hub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'RevertValidAdapt.cs': (t) => t
            .replace('public static int Ping(int x) { Log += "S" + x + ";"; return x + 1; }', 'public int Ping(int x) { Log += "I" + x + ";"; return x + 20; }')
            .replace('tag = 1; Hub.Fn', 'tag = 2; Hub.Fn'),
        },
        after: 'DiffTest.DeclRevertValidAdapterAndRepatchHot.Hub.S.Capture(); return 1;',
      },
      {
        edits: {
          'RevertValidAdapt.cs': (t) => t
            .replace('public int Ping(int x) { Log += "I" + x + ";"; return x + 20; }', 'public static int Ping(int x) { Log += "S" + x + ";"; return x + 1; }')
            .replace('tag = 2; Hub.Fn', 'tag = 1; Hub.Fn'),
        },
      },
      {
        edits: {
          'RevertValidAdapt.cs': (t) => t.replace('public int Helper() => 10;', 'public int Helper() => 99;'),
        },
      },
    ],
    probe: 'DiffTest.DeclRevertValidAdapterAndRepatchHot.Hub.Run()',
  },
  {
    // Nhỏ 2: Sau khi hoàn tác qua __LabAdapters, bản vá tiếp theo xóa hẳn hàm đích Ping trong DLL -> phải từ chối để wrapper không gọi hàm đã xóa
    name: 'DeclRevertAdapterThenDeleteTargetRefused', line: 17, wantHot: false,
    wantReason: /still forward to it/i,
    files: {
      'RevertAdaptDel.cs': ns('DeclRevertAdapterThenDeleteTargetRefused', `
    public class SignalDel
    {
        public int bias = 0;
        public int tag = 1;
        public static int Ping(int x) => x + 1;
        public int Keep() => 77;
        public void Capture() { tag = 1; Hub.Fn = () => bias + Ping(3); }
    }
    public static class Hub
    {
        public static SignalDel S;
        public static Func<int> Fn;
        public static void Setup() { S = new SignalDel(); Fn = null; }
        public static string Run() => Fn != null ? Fn().ToString() : "none";
    }`),
    },
    setup: 'DiffTest.DeclRevertAdapterThenDeleteTargetRefused.Hub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'RevertAdaptDel.cs': (t) => t
            .replace('public static int Ping(int x) => x + 1;', 'public int Ping(int x) => x + 20;')
            .replace('tag = 1; Hub.Fn', 'tag = 2; Hub.Fn'),
        },
        after: 'DiffTest.DeclRevertAdapterThenDeleteTargetRefused.Hub.S.Capture(); return 1;',
      },
      {
        edits: {
          'RevertAdaptDel.cs': (t) => t
            .replace('public int Ping(int x) => x + 20;', 'public static int Ping(int x) => x + 1;')
            .replace('tag = 2; Hub.Fn', 'tag = 1; Hub.Fn'),
        },
      },
      {
        edits: {
          'RevertAdaptDel.cs': (t) => t
            .replace('public static int Ping(int x) => x + 1;', '')
            .replace('Hub.Fn = () => bias + Ping(3);', 'Hub.Fn = () => bias + Keep();'),
        },
      },
    ],
    probe: 'DiffTest.DeclRevertAdapterThenDeleteTargetRefused.Hub.Run()',
  },
  {
    // D3 (phải vá nóng): Bản 1 thêm hàm Hit(int), bản 2 đổi chữ ký / static / kiểu trả về, bản 3 đổi tên thành Strike rồi xóa Hit (không có tham chiếu thoát ra ngoài)
    name: 'AddedMethodThenSigChangeRenameDeleteHot', line: 17,
    files: {
      'D3AddedCycle.cs': ns('AddedMethodThenSigChangeRenameDeleteHot', `
    public class Enemy
    {
        public int hp = 100;
        public void Step() { hp -= 1; }
        public static string Run() { var e = new Enemy(); e.Step(); return e.hp.ToString(); }
    }`),
    },
    editSteps: [
      {
        edits: {
          'D3AddedCycle.cs': (t) => t
            .replace('public void Step() { hp -= 1; }', 'public void Hit(int d) { hp -= d; }\n        public void Step() { Hit(10); }'),
        },
      },
      {
        edits: {
          'D3AddedCycle.cs': (t) => t
            .replace('public void Hit(int d) { hp -= d; }', 'public static int Hit(int d, bool crit) => crit ? d * 3 : d;')
            .replace('public void Step() { Hit(10); }', 'public void Step() { hp -= Hit(10, true); }'),
        },
      },
      {
        edits: {
          'D3AddedCycle.cs': (t) => t
            .replace('public static int Hit(int d, bool crit) => crit ? d * 3 : d;', 'public int Strike(int d) { hp -= d * 4; return hp; }')
            .replace('public void Step() { hp -= Hit(10, true); }', 'public void Step() { Strike(6); }'),
        },
      },
    ],
    probe: 'DiffTest.AddedMethodThenSigChangeRenameDeleteHot.Enemy.Run()',
  },
  {
    // E5 (phải vá nóng như main): Thêm field mới sceneName và đổi chữ lambda static () => ... sang dùng field đó -> ghi Missed (OLD lambda) và vẫn vá nóng
    name: 'AddedFieldUsedInEditedStaticLambdaHot', line: 17,
    diffOk: /OLD lambda/i,
    wantNote: /OLD lambda/i,
    files: {
      'E5NewFieldLambda.cs': ns('AddedFieldUsedInEditedStaticLambdaHot', `
    public class LoaderPanel
    {
        public static string Loaded = "";
        public UnityEngine.Events.UnityEvent onClick = new UnityEngine.Events.UnityEvent();
        public void Bind() { onClick.AddListener(() => { Loaded += "Menu;"; }); }
    }
    public static class LoaderHub
    {
        public static LoaderPanel Pre;
        public static void Setup() { Pre = new LoaderPanel(); Pre.Bind(); }
        public static string Run()
        {
            LoaderPanel.Loaded = "";
            Pre.onClick.Invoke();
            var fresh = new LoaderPanel();
            fresh.Bind();
            fresh.onClick.Invoke();
            return LoaderPanel.Loaded;
        }
    }`),
    },
    setup: 'DiffTest.AddedFieldUsedInEditedStaticLambdaHot.LoaderHub.Setup(); return 1;',
    edits: {
      'E5NewFieldLambda.cs': (t) => t.replace(
        'public void Bind() { onClick.AddListener(() => { Loaded += "Menu;"; }); }',
        'public string sceneName = "Battle";\n        public void Bind() { onClick.AddListener(() => { Loaded += sceneName + ";"; }); }',
      ),
    },
    probe: 'DiffTest.AddedFieldUsedInEditedStaticLambdaHot.LoaderHub.Run()',
  },
  {
    // C2 (trường hợp detour bắt buộc thất bại): Đổi khai báo không thunk được trong khi lambda giữ sẵn nằm trong class generic (không detour được) -> biên dịch đủ
    name: 'DeclNonThunkMustDetourFailRefused', line: 17, wantHot: false,
    wantReason: /cannot be updated in place/i,
    files: {
      'C2MustFail.cs': ns('DeclNonThunkMustDetourFailRefused', `
    public static class ScoreSvc
    {
        public static int Value() => 5;
    }
    public class GenericHolder<T>
    {
        public Func<string> Fn;
        public int tag = 1;
        public void Bind() { Fn = () => ScoreSvc.Value().ToString() + ":" + typeof(T).Name; }
    }
    public static class FailHub
    {
        public static GenericHolder<int> H;
        public static void Setup() { H = new GenericHolder<int>(); H.Bind(); }
        public static string Run() => H.Fn() + "|" + H.tag;
    }`),
    },
    setup: 'DiffTest.DeclNonThunkMustDetourFailRefused.FailHub.Setup(); return 1;',
    edits: {
      'C2MustFail.cs': (t) => t
        .replace('public static int Value() => 5;', 'public static long Value() => 50L;')
        .replace('public void Bind() { Fn = () => ScoreSvc.Value().ToString() + ":" + typeof(T).Name; }',
                 'public void Bind() { tag = 2; Fn = () => ScoreSvc.Value().ToString() + ":" + typeof(T).Name; }'),
    },
    probe: 'DiffTest.DeclNonThunkMustDetourFailRefused.FailHub.Run()',
  },
  {
    // C2 (closure + chuỗi hàm cục bộ): Lambda bắt biến cục bộ gọi LocalA -> LocalB -> Calc đổi int sang long (không thunk được), detour tại chỗ chạy thân mới
    name: 'DeclNonThunkClosureAndLocalFnChainHot', line: 17,
    files: {
      'C2ClosureChain.cs': ns('DeclNonThunkClosureAndLocalFnChainHot', `
    public class ChainCalc
    {
        public Func<string> Del;
        public int tag = 1;
        public int Calc(int x) => x + 1;
        public void Bind(int bonus)
        {
            tag = 1;
            Del = () =>
            {
                string LocalB(int v) => Calc(v).ToString();
                string LocalA(int v) => LocalB(v + bonus);
                return LocalA(4);
            };
        }
    }
    public static class ChainHub
    {
        public static ChainCalc C;
        public static void Setup() { C = new ChainCalc(); C.Bind(3); }
        public static string Run() => C.Del();
    }`),
    },
    setup: 'DiffTest.DeclNonThunkClosureAndLocalFnChainHot.ChainHub.Setup(); return 1;',
    edits: {
      'C2ClosureChain.cs': (t) => t
        .replace('public int Calc(int x) => x + 1;', 'public long Calc(int x) => x * 100L;')
        .replace('tag = 1;\n            Del =', 'tag = 2;\n            Del ='),
    },
    probe: 'DiffTest.DeclNonThunkClosureAndLocalFnChainHot.ChainHub.Run()',
  },
  {
    // C2 (iterator chưa sửa): Coroutine / iterator IEnumerator chưa sửa gọi hàm đổi khai báo không thunk được -> biên dịch đủ
    name: 'DeclNonThunkUneditedIteratorRefused', line: 17, wantHot: false,
    wantReason: /unedited async \/ iterator/i,
    files: {
      'C2IterRefused.cs': `// difftest (deleted after the run)
using System.Collections;
using System.Globalization;
namespace DiffTest.DeclNonThunkUneditedIteratorRefused
{
    public class IterBox
    {
        public string last = "";
        public int Fetch() => 3;
        public IEnumerator StepRoutine()
        {
            yield return null;
            last = Fetch().ToString(CultureInfo.InvariantCulture);
        }
        public static string Run()
        {
            var b = new IterBox();
            var e = b.StepRoutine();
            while (e.MoveNext()) { }
            return b.last;
        }
    }
}
`,
    },
    edits: {
      'C2IterRefused.cs': (t) => t.replace('public int Fetch() => 3;', 'public double Fetch() => 3.5;'),
    },
    probe: 'DiffTest.DeclNonThunkUneditedIteratorRefused.IterBox.Run()',
  },
  {
    // #define / #undef + [Conditional]: Thêm #define đầu file làm bật nhánh #if trong thân hàm và kích hoạt lời gọi [Conditional] (kiểm cả Check.Shape lẫn Holder.ActiveDirectivesText)
    name: 'DefineUndefRebindsBodyAndConditionalHot', line: 17,
    files: {
      'DefUndefCond.cs': `// difftest (deleted after the run)
#define OLD_FLAG
#undef OLD_FLAG
using System.Diagnostics;
namespace DiffTest.DefineUndefRebindsBodyAndConditionalHot
{
    public static class TraceBox
    {
        public static string Log = "";
        [Conditional("LAB_TRACE_ON")]
        public static void Mark(string tag) { Log += "cond:" + tag + ";"; }
        public static string Run()
        {
            Log = "";
            Mark("hit");
#if LAB_TRACE_ON
            Log += "if:on";
#else
            Log += "if:off";
#endif
            return Log;
        }
    }
}
`,
    },
    edits: {
      'DefUndefCond.cs': (t) => t.replace('#define OLD_FLAG', '#define LAB_TRACE_ON\n#define OLD_FLAG'),
    },
    probe: 'DiffTest.DefineUndefRebindsBodyAndConditionalHot.TraceBox.Run()',
  },
  {
    // C4 (initializer của field instance): Chỉ đổi using đầu file làm biểu thức khởi tạo field instance gắn sang hằng/hàm khác -> dựng lại ctor và vá nóng
    name: 'HeaderChangeRebindsFieldInitHot', line: 17,
    files: {
      'HdrFieldInit/Providers.cs': `// difftest (deleted after the run)
namespace DiffTest.HeaderChangeRebindsFieldInitHot.CfgA { public static class Defaults { public static int Hp() => 10; } }
namespace DiffTest.HeaderChangeRebindsFieldInitHot.CfgB { public static class Defaults { public static int Hp() => 250; } }
`,
      'HdrFieldInit/Actor.cs': `// difftest (deleted after the run)
using DiffTest.HeaderChangeRebindsFieldInitHot.CfgA;
namespace DiffTest.HeaderChangeRebindsFieldInitHot
{
    public class Actor
    {
        public int hp = Defaults.Hp();
        public static string Run() => new Actor().hp.ToString();
    }
}
`,
    },
    edits: {
      'HdrFieldInit/Actor.cs': (t) => t.replace(
        'using DiffTest.HeaderChangeRebindsFieldInitHot.CfgA;',
        'using DiffTest.HeaderChangeRebindsFieldInitHot.CfgB;',
      ),
    },
    probe: 'DiffTest.HeaderChangeRebindsFieldInitHot.Actor.Run()',
  },
  {
    // E6 (phải vá nóng): Đổi using đầu file CÙNG LÚC với đổi quyền truy cập (private -> public), giá trị mặc định tham số và giá trị const
    name: 'HeaderChangeWithAccessDefaultConstHot', line: 17,
    files: {
      'E6Combo/BonusExt.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
namespace DiffTest.HeaderChangeWithAccessDefaultConstHot.ExtA { public static class BonusExt { public static int Pick(this List<int> xs) => xs[0] + 1; } }
namespace DiffTest.HeaderChangeWithAccessDefaultConstHot.ExtB { public static class BonusExt { public static int Pick(this List<int> xs) => xs[0] + 50; } }
`,
      'E6Combo/Calc.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using DiffTest.HeaderChangeWithAccessDefaultConstHot.ExtA;
namespace DiffTest.HeaderChangeWithAccessDefaultConstHot
{
    public class Calc
    {
        public const int BaseOffset = 2;
        private int Mul(int x, int factor = 3) => x * factor + BaseOffset;
        public static string Run()
        {
            var xs = new List<int> { 4 };
            return (new Calc().Mul(xs.Pick())).ToString();
        }
    }
}
`,
    },
    edits: {
      'E6Combo/Calc.cs': (t) => t
        .replace('using DiffTest.HeaderChangeWithAccessDefaultConstHot.ExtA;', 'using DiffTest.HeaderChangeWithAccessDefaultConstHot.ExtB;')
        .replace('public const int BaseOffset = 2;', 'public const int BaseOffset = 10;')
        .replace('private int Mul(int x, int factor = 3)', 'public int Mul(int x, int factor = 5)'),
    },
    probe: 'DiffTest.HeaderChangeWithAccessDefaultConstHot.Calc.Run()',
  },
  {
    // Nhỏ 4: Đổi phần đầu file (using) làm đổi gắn kết bên trong một lambda của class generic không detour được -> phải từ chối thay vì chỉ ghi Missed
    name: 'HeaderChangeUndetourableLambdaRefused', line: 17, wantHot: false,
    wantReason: /modified using \/ preprocessor directives/i,
    files: {
      'HdrLamFail/ExtDefs.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
namespace DiffTest.HeaderChangeUndetourableLambdaRefused.A { public static class E { public static int Top(this List<int> xs) => xs[0] + 1; } }
namespace DiffTest.HeaderChangeUndetourableLambdaRefused.B { public static class E { public static int Top(this List<int> xs) => xs[0] + 90; } }
`,
      'HdrLamFail/Holder.cs': `// difftest (deleted after the run)
using System;
using System.Collections.Generic;
using DiffTest.HeaderChangeUndetourableLambdaRefused.A;
namespace DiffTest.HeaderChangeUndetourableLambdaRefused
{
    public class GenBox<T>
    {
        public Func<int> Saved;
        public void Bind()
        {
            var xs = new List<int> { 5 };
            Saved = () => xs.Top() + typeof(T).Name.Length;
        }
    }
    public static class HdrLamHub
    {
        public static GenBox<int> B;
        public static void Setup() { B = new GenBox<int>(); B.Bind(); }
        public static string Run() => B.Saved().ToString();
    }
}
`,
    },
    setup: 'DiffTest.HeaderChangeUndetourableLambdaRefused.HdrLamHub.Setup(); return 1;',
    edits: {
      'HdrLamFail/Holder.cs': (t) => t.replace(
        'using DiffTest.HeaderChangeUndetourableLambdaRefused.A;',
        'using DiffTest.HeaderChangeUndetourableLambdaRefused.B;',
      ),
    },
    probe: 'DiffTest.HeaderChangeUndetourableLambdaRefused.HdrLamHub.Run()',
  },
  {
    // using static và using alias đổi ở đầu file chỉ làm đổi gắn kết thân hàm -> vá nóng
    name: 'UsingStaticAndAliasBodyRebindHot', line: 17,
    files: {
      'UsingStaticAlias/MathSets.cs': `// difftest (deleted after the run)
namespace DiffTest.UsingStaticAndAliasBodyRebindHot
{
    public static class MathSetA { public static int Scale(int x) => x * 2; }
    public static class MathSetB { public static int Scale(int x) => x * 10; }
    public static class BiasA { public static int Add(int x) => x + 1; }
    public static class BiasB { public static int Add(int x) => x + 7; }
}
`,
      'UsingStaticAlias/Worker.cs': `// difftest (deleted after the run)
using static DiffTest.UsingStaticAndAliasBodyRebindHot.MathSetA;
using Bias = DiffTest.UsingStaticAndAliasBodyRebindHot.BiasA;
namespace DiffTest.UsingStaticAndAliasBodyRebindHot
{
    public static class Worker
    {
        public static string Run() => Bias.Add(Scale(3)).ToString();
    }
}
`,
    },
    edits: {
      'UsingStaticAlias/Worker.cs': (t) => t
        .replace('using static DiffTest.UsingStaticAndAliasBodyRebindHot.MathSetA;', 'using static DiffTest.UsingStaticAndAliasBodyRebindHot.MathSetB;')
        .replace('using Bias = DiffTest.UsingStaticAndAliasBodyRebindHot.BiasA;', 'using Bias = DiffTest.UsingStaticAndAliasBodyRebindHot.BiasB;'),
    },
    probe: 'DiffTest.UsingStaticAndAliasBodyRebindHot.Worker.Run()',
  },
  {
    // Nhỏ 5 (đường đổi phần đầu file): Cấu trúc gắn theo mẫu (foreach deconstruct, mẫu vị trí is (a, b), LINQ orderby) đổi gắn kết khi đổi using -> vá nóng
    name: 'PatternBindingsHeaderRebindHot', line: 17,
    files: {
      'PatBindHot/Model.cs': `// difftest (deleted after the run)
using System;
using System.Collections.Generic;
using System.Linq;
namespace DiffTest.PatternBindingsHeaderRebindHot
{
    public class PairItem
    {
        public int X;
        public PairItem(int x) { X = x; }
        public void Deconstruct(out int a, out int b) { a = X; b = 1; }
    }
}
namespace DiffTest.PatternBindingsHeaderRebindHot.OrderExt
{
    public static class PairCustomOps
    {
        public static IOrderedEnumerable<PairItem> OrderBy<TK>(this List<PairItem> src, Func<PairItem, TK> _) => src.OrderByDescending(p => p.X);
    }
}
namespace DiffTest.PatternBindingsHeaderRebindHot.Custom
{
    public class BoxedPair
    {
        public int V;
        public BoxedPair(int v) { V = v; }
    }
    public static class BoxDeconA
    {
        public static void Deconstruct(this BoxedPair p, out int a, out int b) { a = p.V; b = 2; }
    }
    public static class BoxDeconB
    {
        public static void Deconstruct(this BoxedPair p, out int a, out int b) { a = p.V * 10; b = 9; }
    }
}
`,
      'PatBindHot/Runner.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using System.Linq;
using static DiffTest.PatternBindingsHeaderRebindHot.Custom.BoxDeconA;
using BoxedPair = DiffTest.PatternBindingsHeaderRebindHot.Custom.BoxedPair;
namespace DiffTest.PatternBindingsHeaderRebindHot
{
    public static class Runner
    {
        public static string Run()
        {
            var boxes = new List<BoxedPair> { new BoxedPair(3) };
            int sum = 0;
            foreach (var (u, v) in boxes) sum += u + v;
            object any = new BoxedPair(4);
            if (any is BoxedPair(var p, var q)) sum += p + q;
            var items = new List<PairItem> { new PairItem(1), new PairItem(8) };
            var first = (from it in items orderby it.X select it.X).First();
            return sum + "|" + first;
        }
    }
}
`,
    },
    edits: {
      'PatBindHot/Runner.cs': (t) => t.replace(
        'using static DiffTest.PatternBindingsHeaderRebindHot.Custom.BoxDeconA;',
        'using DiffTest.PatternBindingsHeaderRebindHot.OrderExt;\nusing static DiffTest.PatternBindingsHeaderRebindHot.Custom.BoxDeconB;',
      ),
    },
    probe: 'DiffTest.PatternBindingsHeaderRebindHot.Runner.Run()',
  },
  {
    // Nhỏ 5 (đường chuyển file partial): Chuyển hàm dùng foreach deconstruct / mẫu vị trí / orderby sang file partial khác using -> biên dịch đủ
    name: 'PartialMovePatternBindingsRefused', line: 17, wantHot: false,
    wantReason: /moved .* binds to/i,
    files: {
      'PatBindMove/Defs.cs': `// difftest (deleted after the run)
namespace DiffTest.PartialMovePatternBindingsRefused
{
    public class Entry { public int N; public Entry(int n) { N = n; } }
}
namespace DiffTest.PartialMovePatternBindingsRefused.A
{
    public static class DeconExt { public static void Deconstruct(this DiffTest.PartialMovePatternBindingsRefused.Entry e, out int a, out int b) { a = e.N; b = 1; } }
}
namespace DiffTest.PartialMovePatternBindingsRefused.B
{
    public static class DeconExt { public static void Deconstruct(this DiffTest.PartialMovePatternBindingsRefused.Entry e, out int a, out int b) { a = e.N * 10; b = 5; } }
}
`,
      'PatBindMove/Hero.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using DiffTest.PartialMovePatternBindingsRefused.A;
namespace DiffTest.PartialMovePatternBindingsRefused
{
    public class Hero
    {
        public int Eval()
        {
            var xs = new List<Entry> { new Entry(2) };
            int s = 0;
            foreach (var (a, b) in xs) s += a + b;
            object o = new Entry(3);
            if (o is Entry(var c, var d)) s += c + d;
            return s;
        }
        public static string Run() => new Hero().Eval().ToString();
    }
}
`,
    },
    edits: {
      'PatBindMove/Hero.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using DiffTest.PartialMovePatternBindingsRefused.A;
namespace DiffTest.PartialMovePatternBindingsRefused
{
    public partial class Hero
    {
        public static string Run() => new Hero().Eval().ToString();
    }
}
`,
      'PatBindMove/Hero.Part2.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using DiffTest.PartialMovePatternBindingsRefused.B;
namespace DiffTest.PartialMovePatternBindingsRefused
{
    public partial class Hero
    {
        public int Eval()
        {
            var xs = new List<Entry> { new Entry(2) };
            int s = 0;
            foreach (var (a, b) in xs) s += a + b;
            object o = new Entry(3);
            if (o is Entry(var c, var d)) s += c + d;
            return s;
        }
    }
}
`,
    },
    probe: 'DiffTest.PartialMovePatternBindingsRefused.Hero.Run()',
  },
  {
    // M1 mở rộng: Chuyển static constructor / nested delegate / destructor sang file partial mới có using khác -> biên dịch đủ
    name: 'PartialMoveCctorDelegateDestructorRefused', line: 17, wantHot: false,
    wantReason: /moved .* different using/i,
    files: {
      'MoveSpecial/Defs.cs': `// difftest (deleted after the run)
namespace DiffTest.PartialMoveCctorDelegateDestructorRefused.A { public static class Cfg { public static int InitVal() => 11; } }
namespace DiffTest.PartialMoveCctorDelegateDestructorRefused.B { public static class Cfg { public static int InitVal() => 99; } }
`,
      'MoveSpecial/Hero.cs': `// difftest (deleted after the run)
using DiffTest.PartialMoveCctorDelegateDestructorRefused.A;
namespace DiffTest.PartialMoveCctorDelegateDestructorRefused
{
    public class Hero
    {
        public delegate int NestedOp(int x);
        public static int Boot;
        static Hero() { Boot = Cfg.InitVal(); }
        ~Hero() { }
        public static string Run() => Boot.ToString();
    }
}
`,
    },
    edits: {
      'MoveSpecial/Hero.cs': `// difftest (deleted after the run)
using DiffTest.PartialMoveCctorDelegateDestructorRefused.A;
namespace DiffTest.PartialMoveCctorDelegateDestructorRefused
{
    public partial class Hero
    {
        public static int Boot;
        public static string Run() => Boot.ToString();
    }
}
`,
      'MoveSpecial/Hero.Special.cs': `// difftest (deleted after the run)
using DiffTest.PartialMoveCctorDelegateDestructorRefused.B;
namespace DiffTest.PartialMoveCctorDelegateDestructorRefused
{
    public partial class Hero
    {
        public delegate int NestedOp(int x);
        static Hero() { Boot = Cfg.InitVal(); }
        ~Hero() { }
    }
}
`,
    },
    probe: 'DiffTest.PartialMoveCctorDelegateDestructorRefused.Hero.Run()',
  },
  {
    // L2 + D2 + Nhỏ 1: Viết lại đối số đặt tên đảo thứ tự không hằng (đúng thứ tự tính trái->phải), ép kiểu receiver class cha, đích extension ở dạng static, params, bỏ trống tùy chọn giữa, ref/out, và không chặn nhầm Vector3.Set / Debug
    name: 'ParamSwapReorderNonConstExtParamsOptRefHot', line: 17,
    files: {
      'L2FullSuite.cs': `// difftest (deleted after the run)
using UnityEngine;
namespace DiffTest.ParamSwapReorderNonConstExtParamsOptRefHot
{
    public class BaseTarget
    {
        public string log = "";
        public int Set(int a, int b) { log += "calc:" + a + "," + b + ";"; return a * 10 + b; }
        public int WithOpt(int first, int mid = 20, params int[] tail) => first * 100 + mid + tail.Length;
        public void UpdateRef(ref int acc, out int code, int scale = 2) { acc += scale; code = acc * 10; }
    }
    public class SubTarget : BaseTarget
    {
        public int Set(int otherX, int otherY) => -999;
        public int ExtCompute(object wrongInstanceOverload) => -888;
    }
    public static class TargetExt
    {
        public static int ExtCompute(this BaseTarget t, int alpha, int beta)
        {
            t.log += "ext:" + alpha + "," + beta + ";";
            return alpha * 10 + beta;
        }
    }
    public static class Runner
    {
        static string order = "";
        static SubTarget GetSub(SubTarget s) { order += "R;"; return s; }
        static int EvalArg(string tag, int v) { order += tag + ";"; return v; }
        public static string Run() => "init";
    }
}
`,
    },
    edits: {
      'L2FullSuite.cs': (t) => t
        .replace('public int Set(int a, int b)', 'public int Set(int b, int a)')
        .replace('public int WithOpt(int first, int mid = 20, params int[] tail) => first * 100 + mid + tail.Length;',
                 'public int WithOpt(int one, int mid = 20, params int[] rest) => one * 100 + mid + rest.Length;')
        .replace('public void UpdateRef(ref int acc, out int code, int scale = 2) { acc += scale; code = acc * 10; }',
                 'public void UpdateRef(ref int total, out int status, int factor = 2) { total += factor; status = total * 10; }')
        .replace('public static int ExtCompute(this BaseTarget t, int alpha, int beta)', 'public static int ExtCompute(this BaseTarget t, int beta, int alpha)')
        .replace('public static string Run() => "init";', `public static string Run()
        {
            order = "";
            var sub = new SubTarget();
            int r1 = GetSub(sub).Set(a: EvalArg("A", 3), b: EvalArg("B", 7));
            int r2 = GetSub(sub).ExtCompute(alpha: EvalArg("C", 4), beta: EvalArg("D", 8));
            int r3 = sub.WithOpt(one: 1, rest: 9);
            int r4 = sub.WithOpt(one: 2);
            int acc = 5;
            int status;
            sub.UpdateRef(total: ref acc, status: out status);
            Vector3 vec = Vector3.zero;
            vec.Set(newY: EvalArg("VY", 2), newX: EvalArg("VX", 1), newZ: 3f);
            return order + "|" + sub.log + "|" + r1 + "," + r2 + "," + r3 + "," + r4 + "," + acc + "," + status + "|" + vec.x + "," + vec.y;
        }`),
    },
    probe: 'DiffTest.ParamSwapReorderNonConstExtParamsOptRefHot.Runner.Run()',
  },
  {
    // D2 (từ chối khi receiver là struct và đối số đặt tên đảo thứ tự có tác dụng phụ): không được chép struct qua tham số lambda làm mất thay đổi trên field struct
    name: 'ParamSwapStructReceiverSideEffectsRefused', line: 17, wantHot: false,
    wantReason: /struct receiver/i,
    files: {
      'D2StructRecv.cs': ns('ParamSwapStructReceiverSideEffectsRefused', `
    public struct MutVec
    {
        public int X, Y;
        public void Set(int a, int b) { X = a; Y = b; }
    }
    public class Holder
    {
        public MutVec pos;
        public string order = "";
        int Step(string tag, int v) { order += tag; return v; }
        public string RunInst() { pos.Set(a: Step("1", 10), b: Step("2", 20)); return order + ":" + pos.X + "," + pos.Y; }
        public static string Run() => new Holder().RunInst();
    }`),
    },
    edits: {
      'D2StructRecv.cs': (t) => t
        .replace('public void Set(int a, int b) { X = a; Y = b; }', 'public void Set(int b, int a) { X = a; Y = b; }'),
    },
    probe: 'DiffTest.ParamSwapStructReceiverSideEffectsRefused.Holder.Run()',
  },
  {
    // E8 (phải vá nóng): Lời gọi base.Compute(...) tới hàm ảo của lớp cha có đối số đặt tên
    name: 'VirtualBaseCallNamedArgsHot', line: 17,
    files: {
      'E8BaseVirtualNamed.cs': ns('VirtualBaseCallNamedArgsHot', `
    public class BaseCalc
    {
        public virtual int Compute(int val, int scale) => val * scale;
    }
    public class SubCalc : BaseCalc
    {
        public override int Compute(int val, int scale) => base.Compute(val, scale) + 1;
        public static string Run() => new SubCalc().Compute(4, 5).ToString();
    }`),
    },
    edits: {
      'E8BaseVirtualNamed.cs': (t) => t.replace(
        'public override int Compute(int val, int scale) => base.Compute(val, scale) + 1;',
        'public override int Compute(int val, int scale) => base.Compute(scale: scale + 2, val: val + 1) + 10;',
      ),
    },
    probe: 'DiffTest.VirtualBaseCallNamedArgsHot.SubCalc.Run()',
  },
  {
    // E7a: Đổi thứ tự field có initializer instance trong class (first <-> second) -> biên dịch đủ (không được trả nochange)
    name: 'ClassInstanceFieldInitReorderRefused', line: 17, wantHot: false,
    wantReason: /reordered instance field/i,
    files: {
      'E7InstOrder.cs': ns('ClassInstanceFieldInitReorderRefused', `
    public class SeqClass
    {
        static int seq;
        static int Next() => ++seq;
        public int first = Next();
        public int second = Next();
        public static string Run() { seq = 0; var s = new SeqClass(); return s.first + "|" + s.second; }
    }`),
    },
    edits: {
      'E7InstOrder.cs': (t) => t.replace(
        'public int first = Next();\n        public int second = Next();',
        'public int second = Next();\n        public int first = Next();',
      ),
    },
    probe: 'DiffTest.ClassInstanceFieldInitReorderRefused.SeqClass.Run()',
  },
  {
    // E7b: Đổi thứ tự field static có initializer trong class (static A = B + 1; static B = 5;) -> biên dịch đủ
    name: 'ClassStaticFieldInitReorderRefused', line: 17, wantHot: false,
    wantReason: /reordered static field/i,
    files: {
      'E7StatOrder.cs': ns('ClassStaticFieldInitReorderRefused', `
    public class StatSeq
    {
        public static int A = B + 1;
        public static int B = 5;
        public static string Run() => A + "|" + B;
    }`),
    },
    edits: {
      'E7StatOrder.cs': (t) => t.replace(
        'public static int A = B + 1;\n        public static int B = 5;',
        'public static int B = 5;\n        public static int A = B + 1;',
      ),
    },
    probe: 'DiffTest.ClassStaticFieldInitReorderRefused.StatSeq.Run()',
  },
  {
    // E7c (phải vá nóng): Đổi vị trí static constructor và nested delegate quanh các field instance của struct mà giữ nguyên thứ tự field instance
    name: 'StructNonFieldReorderHot', line: 17,
    files: {
      'E7StructFilter.cs': ns('StructNonFieldReorderHot', `
    public struct PairStruct
    {
        public static int Boot;
        static PairStruct() { Boot = 3; }
        public delegate int MapDel(int v);
        public int x;
        public int y;
        public int Sum() => x + y + Boot;
        public static string Run() { var p = new PairStruct { x = 4, y = 5 }; return p.Sum().ToString(); }
    }`),
    },
    edits: {
      'E7StructFilter.cs': (t) => t.replace(
        `static PairStruct() { Boot = 3; }
        public delegate int MapDel(int v);
        public int x;
        public int y;
        public int Sum() => x + y + Boot;`,
        `public int x;
        public int y;
        public delegate int MapDel(int v);
        static PairStruct() { Boot = 3; }
        public int Sum() => (x + y) * 10 + Boot;`,
      ),
    },
    probe: 'DiffTest.StructNonFieldReorderHot.PairStruct.Run()',
  },
  {
    // Callback Editor mới bổ sung (OnWillSaveAssets, ShowButton, OnAssignMaterialModel, OnGeneratedCSProjectFiles) -> biên dịch đủ
    name: 'EditorExtraCallbacksAddedRefused', line: 17, wantHot: false,
    wantReason: /ShowButton|OnWillSaveAssets|OnAssignMaterialModel|OnGeneratedCSProjectFiles/i,
    files: {
      'EditorExtraCb/UnityLab.DiffTest.EditorExtraCb.asmdef': '{\n  "name": "UnityLab.DiffTest.EditorExtraCb",\n  "includePlatforms": ["Editor"],\n  "autoReferenced": true\n}\n',
      'EditorExtraCb/ExtraCbTypes.cs': `// difftest (deleted after the run)
using UnityEngine;
using UnityEditor;
namespace DiffTest.EditorExtraCallbacksAddedRefused
{
    public class SaveModProc : UnityEditor.AssetModificationProcessor { public static int s = 1; }
    public class LockBtnWin : EditorWindow { public int w = 2; }
    public class ModelMatProc : AssetPostprocessor { public int m = 3; }
    public static class ExtraCbProbe
    {
        public static string Run()
        {
            var inst = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            var stat = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            return (typeof(SaveModProc).GetMethod("OnWillSaveAssets", stat) != null)
                + "|" + (typeof(LockBtnWin).GetMethod("ShowButton", inst) != null)
                + "|" + (typeof(ModelMatProc).GetMethod("OnAssignMaterialModel", inst) != null)
                + "|" + (typeof(ModelMatProc).GetMethod("OnGeneratedCSProjectFiles", stat) != null);
        }
    }
}
`,
    },
    edits: {
      'EditorExtraCb/ExtraCbTypes.cs': (t) => t
        .replace('public static int s = 1;', 'public static int s = 1;\n        static string[] OnWillSaveAssets(string[] paths) => paths;')
        .replace('public int w = 2;', 'public int w = 2;\n        void ShowButton(Rect r) { w += 1; }')
        .replace('public int m = 3;', 'public int m = 3;\n        Material OnAssignMaterialModel(Material mat, Renderer r) => mat;\n        static void OnGeneratedCSProjectFiles() { }'),
    },
    probe: 'DiffTest.EditorExtraCallbacksAddedRefused.ExtraCbProbe.Run()',
  },
  {
    // C4 + Nhỏ 9: extern alias ở đầu file và trong namespace (kèm csc.rsp -r:ExtA=... -r:ExtB=...), đổi phần đầu file sang alias khác -> Holder phát extern alias trước using (không lỗi CS0439) và vá nóng
    name: 'ExternAliasHeaderRebindHot', line: 17,
    files: {
      'ExtAliasAsm/UlDiffExtLibA.dll': Buffer.from('TVqQAAMAAAAEAAAA//8AALgAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAAA4fug4AtAnNIbgBTM0hVGhpcyBwcm9ncmFtIGNhbm5vdCBiZSBydW4gaW4gRE9TIG1vZGUuDQ0KJAAAAAAAAABQRQAATAEDAMnXP74AAAAAAAAAAOAAIiALATAAAAYAAAAGAAAAAAAAaiUAAAAgAAAAQAAAAAAAEAAgAAAAAgAABAAAAAAAAAAEAAAAAAAAAACAAAAAAgAAAAAAAAMAYIUAABAAABAAAAAAEAAAEAAAAAAAABAAAAAAAAAAAAAAABglAABPAAAAAEAAAEQDAAAAAAAAAAAAAAAAAAAAAAAAAGAAAAwAAAD8JAAAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAAACAAAAAAAAAAAAAAACCAAAEgAAAAAAAAAAAAAAC50ZXh0AAAAcAUAAAAgAAAABgAAAAIAAAAAAAAAAAAAAAAAACAAAGAucnNyYwAAAEQDAAAAQAAAAAQAAAAIAAAAAAAAAAAAAAAAAABAAABALnJlbG9jAAAMAAAAAGAAAAACAAAADAAAAAAAAAAAAAAAAAAAQAAAQgAAAAAAAAAAAAAAAAAAAABMJQAAAAAAAEgAAAACAAUAWCAAAKQEAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABYCHwpYKgAAQlNKQgEAAQAAAAAADAAAAHY0LjAuMzAzMTkAAAAABQBsAAAAZAEAACN+AADQAQAA7AEAACNTdHJpbmdzAAAAALwDAAAEAAAAI1VTAMADAAAQAAAAI0dVSUQAAADQAwAA1AAAACNCbG9iAAAAAAAAAAIAAAFHFQAACQAAAAD6ATMAFgAAAQAAAAwAAAACAAAAAQAAAAEAAAAKAAAACgAAAAEAAAABAAAAAABtAQEAAAAAAAYA2wCxAQYALQGxAQYANQCeAQ8A0QEAAAYAYABLAQYAFAGGAQYAvACGAQYAeQCGAQYAlgCGAQYA+wCGAQYASQCGAQYA4AF/AQAAAAABAAAAAAABAAEAgQEQAGUBHQAxAAEAAQBQIAAAAACWABgAHgABAAAAAQDnAQkAmAEBABEAmAEGABkAmAEKACkAmAEQADEAmAEQADkAmAEQAEEAmAEQAEkAmAEQAFEAmAEQAFkAmAEQAC4ACwAjAC4AEwAsAC4AGwBLAC4AIwBUAC4AKwCcAC4AMwCvAC4AOwC8AC4AQwDJAC4ASwCcAC4AUwCcAASAAAABAAAAAAAAAAAAAAAAAAoAAAACAAEAAAAAAAAAAAAVACkAAAAAAAAAAAAAPE1vZHVsZT4AVWxEaWZmRXh0TGliQQBDYWxjAExpYkEuU2hhcmVkAG5ldHN0YW5kYXJkAERlYnVnZ2FibGVBdHRyaWJ1dGUAQXNzZW1ibHlUaXRsZUF0dHJpYnV0ZQBUYXJnZXRGcmFtZXdvcmtBdHRyaWJ1dGUAQXNzZW1ibHlGaWxlVmVyc2lvbkF0dHJpYnV0ZQBBc3NlbWJseUluZm9ybWF0aW9uYWxWZXJzaW9uQXR0cmlidXRlAEFzc2VtYmx5Q29uZmlndXJhdGlvbkF0dHJpYnV0ZQBDb21waWxhdGlvblJlbGF4YXRpb25zQXR0cmlidXRlAEFzc2VtYmx5UHJvZHVjdEF0dHJpYnV0ZQBBc3NlbWJseUNvbXBhbnlBdHRyaWJ1dGUAUnVudGltZUNvbXBhdGliaWxpdHlBdHRyaWJ1dGUAU3lzdGVtLlJ1bnRpbWUuVmVyc2lvbmluZwBNYXRoQXBpAFVsRGlmZkV4dExpYkEuZGxsAFN5c3RlbQBTeXN0ZW0uUmVmbGVjdGlvbgAuY3RvcgBTeXN0ZW0uRGlhZ25vc3RpY3MAU3lzdGVtLlJ1bnRpbWUuQ29tcGlsZXJTZXJ2aWNlcwBEZWJ1Z2dpbmdNb2RlcwBPYmplY3QAeAAAAAAAAAAANYBHWzY8aEO2gP4dakeDAAAEIAEBCAMgAAEFIAEBEREEIAEBDgjMexP/zS3dUQQAAQgICAEACAAAAAAAHgEAAQBUAhZXcmFwTm9uRXhjZXB0aW9uVGhyb3dzAQgBAAIAAAAAAEcBABkuTkVUU3RhbmRhcmQsVmVyc2lvbj12Mi4xAQBUDhRGcmFtZXdvcmtEaXNwbGF5TmFtZREuTkVUIFN0YW5kYXJkIDIuMRIBAA1VbERpZmZFeHRMaWJBAAAMAQAHUmVsZWFzZQAADAEABzEuMC4wLjAAAAoBAAUxLjAuMAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAEAlAAAAAAAAAAAAAFolAAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAABMJQAAAAAAAAAAAAAAAF9Db3JEbGxNYWluAG1zY29yZWUuZGxsAAAAAAD/JQAgABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAEAAAABgAAIAAAAAAAAAAAAAAAAAAAAEAAQAAADAAAIAAAAAAAAAAAAAAAAAAAAEAAAAAAEgAAABYQAAA6AIAAAAAAAAAAAAA6AI0AAAAVgBTAF8AVgBFAFIAUwBJAE8ATgBfAEkATgBGAE8AAAAAAL0E7/4AAAEAAAABAAAAAAAAAAEAAAAAAD8AAAAAAAAABAAAAAIAAAAAAAAAAAAAAAAAAABEAAAAAQBWAGEAcgBGAGkAbABlAEkAbgBmAG8AAAAAACQABAAAAFQAcgBhAG4AcwBsAGEAdABpAG8AbgAAAAAAAACwBEgCAAABAFMAdAByAGkAbgBnAEYAaQBsAGUASQBuAGYAbwAAACQCAAABADAAMAAwADAAMAA0AGIAMAAAADwADgABAEMAbwBtAHAAYQBuAHkATgBhAG0AZQAAAAAAVQBsAEQAaQBmAGYARQB4AHQATABpAGIAQQAAAEQADgABAEYAaQBsAGUARABlAHMAYwByAGkAcAB0AGkAbwBuAAAAAABVAGwARABpAGYAZgBFAHgAdABMAGkAYgBBAAAAMAAIAAEARgBpAGwAZQBWAGUAcgBzAGkAbwBuAAAAAAAxAC4AMAAuADAALgAwAAAARAASAAEASQBuAHQAZQByAG4AYQBsAE4AYQBtAGUAAABVAGwARABpAGYAZgBFAHgAdABMAGkAYgBBAC4AZABsAGwAAAAoAAIAAQBMAGUAZwBhAGwAQwBvAHAAeQByAGkAZwBoAHQAAAAgAAAATAASAAEATwByAGkAZwBpAG4AYQBsAEYAaQBsAGUAbgBhAG0AZQAAAFUAbABEAGkAZgBmAEUAeAB0AEwAaQBiAEEALgBkAGwAbAAAADwADgABAFAAcgBvAGQAdQBjAHQATgBhAG0AZQAAAAAAVQBsAEQAaQBmAGYARQB4AHQATABpAGIAQQAAADAABgABAFAAcgBvAGQAdQBjAHQAVgBlAHIAcwBpAG8AbgAAADEALgAwAC4AMAAAADgACAABAEEAcwBzAGUAbQBiAGwAeQAgAFYAZQByAHMAaQBvAG4AAAAxAC4AMAAuADAALgAwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAAwAAABsNQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=', 'base64'),
      'ExtAliasAsm/UlDiffExtLibB.dll': Buffer.from('TVqQAAMAAAAEAAAA//8AALgAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAAA4fug4AtAnNIbgBTM0hVGhpcyBwcm9ncmFtIGNhbm5vdCBiZSBydW4gaW4gRE9TIG1vZGUuDQ0KJAAAAAAAAABQRQAATAEDABisbq4AAAAAAAAAAOAAIiALATAAAAYAAAAGAAAAAAAAbiUAAAAgAAAAQAAAAAAAEAAgAAAAAgAABAAAAAAAAAAEAAAAAAAAAACAAAAAAgAAAAAAAAMAYIUAABAAABAAAAAAEAAAEAAAAAAAABAAAAAAAAAAAAAAABwlAABPAAAAAEAAAEQDAAAAAAAAAAAAAAAAAAAAAAAAAGAAAAwAAAAAJQAAHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAAACAAAAAAAAAAAAAAACCAAAEgAAAAAAAAAAAAAAC50ZXh0AAAAdAUAAAAgAAAABgAAAAIAAAAAAAAAAAAAAAAAACAAAGAucnNyYwAAAEQDAAAAQAAAAAQAAAAIAAAAAAAAAAAAAAAAAABAAABALnJlbG9jAAAMAAAAAGAAAAACAAAADAAAAAAAAAAAAAAAAAAAQAAAQgAAAAAAAAAAAAAAAAAAAABQJQAAAAAAAEgAAAACAAUAXCAAAKQEAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACICIMgAAABYKgAAAEJTSkIBAAEAAAAAAAwAAAB2NC4wLjMwMzE5AAAAAAUAbAAAAGQBAAAjfgAA0AEAAOwBAAAjU3RyaW5ncwAAAAC8AwAABAAAACNVUwDAAwAAEAAAACNHVUlEAAAA0AMAANQAAAAjQmxvYgAAAAAAAAACAAABRxUAAAkAAAAA+gEzABYAAAEAAAAMAAAAAgAAAAEAAAABAAAACgAAAAoAAAABAAAAAQAAAAAAbQEBAAAAAAAGANsAsQEGAC0BsQEGADUAngEPANEBAAAGAGAASwEGABQBhgEGALwAhgEGAHkAhgEGAJYAhgEGAPsAhgEGAEkAhgEGAOABfwEAAAAAAQAAAAAAAQABAIEBEABlAR0AMQABAAEAUCAAAAAAlgAYAB4AAQAAAAEA5wEJAJgBAQARAJgBBgAZAJgBCgApAJgBEAAxAJgBEAA5AJgBEABBAJgBEABJAJgBEABRAJgBEABZAJgBEAAuAAsAIwAuABMALAAuABsASwAuACMAVAAuACsAnAAuADMArwAuADsAvAAuAEMAyQAuAEsAnAAuAFMAnAAEgAAAAQAAAAAAAAAAAAAAAAAKAAAAAgABAAAAAAAAAAAAFQApAAAAAAAAAAAAADxNb2R1bGU+AFVsRGlmZkV4dExpYkIAQ2FsYwBMaWJCLlNoYXJlZABuZXRzdGFuZGFyZABEZWJ1Z2dhYmxlQXR0cmlidXRlAEFzc2VtYmx5VGl0bGVBdHRyaWJ1dGUAVGFyZ2V0RnJhbWV3b3JrQXR0cmlidXRlAEFzc2VtYmx5RmlsZVZlcnNpb25BdHRyaWJ1dGUAQXNzZW1ibHlJbmZvcm1hdGlvbmFsVmVyc2lvbkF0dHJpYnV0ZQBBc3NlbWJseUNvbmZpZ3VyYXRpb25BdHRyaWJ1dGUAQ29tcGlsYXRpb25SZWxheGF0aW9uc0F0dHJpYnV0ZQBBc3NlbWJseVByb2R1Y3RBdHRyaWJ1dGUAQXNzZW1ibHlDb21wYW55QXR0cmlidXRlAFJ1bnRpbWVDb21wYXRpYmlsaXR5QXR0cmlidXRlAFN5c3RlbS5SdW50aW1lLlZlcnNpb25pbmcATWF0aEFwaQBVbERpZmZFeHRMaWJCLmRsbABTeXN0ZW0AU3lzdGVtLlJlZmxlY3Rpb24ALmN0b3IAU3lzdGVtLkRpYWdub3N0aWNzAFN5c3RlbS5SdW50aW1lLkNvbXBpbGVyU2VydmljZXMARGVidWdnaW5nTW9kZXMAT2JqZWN0AHgAAAAAAAAAABCkb7AVoRpGpl9mBs/lYrcABCABAQgDIAABBSABARERBCABAQ4IzHsT/80t3VEEAAEICAgBAAgAAAAAAB4BAAEAVAIWV3JhcE5vbkV4Y2VwdGlvblRocm93cwEIAQACAAAAAABHAQAZLk5FVFN0YW5kYXJkLFZlcnNpb249djIuMQEAVA4URnJhbWV3b3JrRGlzcGxheU5hbWURLk5FVCBTdGFuZGFyZCAyLjESAQANVWxEaWZmRXh0TGliQgAADAEAB1JlbGVhc2UAAAwBAAcxLjAuMC4wAAAKAQAFMS4wLjAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAABEJQAAAAAAAAAAAABeJQAAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAUCUAAAAAAAAAAAAAAABfQ29yRGxsTWFpbgBtc2NvcmVlLmRsbAAAAAAA/yUAIAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAEAAAABgAAIAAAAAAAAAAAAAAAAAAAAEAAQAAADAAAIAAAAAAAAAAAAAAAAAAAAEAAAAAAEgAAABYQAAA6AIAAAAAAAAAAAAA6AI0AAAAVgBTAF8AVgBFAFIAUwBJAE8ATgBfAEkATgBGAE8AAAAAAL0E7/4AAAEAAAABAAAAAAAAAAEAAAAAAD8AAAAAAAAABAAAAAIAAAAAAAAAAAAAAAAAAABEAAAAAQBWAGEAcgBGAGkAbABlAEkAbgBmAG8AAAAAACQABAAAAFQAcgBhAG4AcwBsAGEAdABpAG8AbgAAAAAAAACwBEgCAAABAFMAdAByAGkAbgBnAEYAaQBsAGUASQBuAGYAbwAAACQCAAABADAAMAAwADAAMAA0AGIAMAAAADwADgABAEMAbwBtAHAAYQBuAHkATgBhAG0AZQAAAAAAVQBsAEQAaQBmAGYARQB4AHQATABpAGIAQgAAAEQADgABAEYAaQBsAGUARABlAHMAYwByAGkAcAB0AGkAbwBuAAAAAABVAGwARABpAGYAZgBFAHgAdABMAGkAYgBCAAAAMAAIAAEARgBpAGwAZQBWAGUAcgBzAGkAbwBuAAAAAAAxAC4AMAAuADAALgAwAAAARAASAAEASQBuAHQAZQByAG4AYQBsAE4AYQBtAGUAAABVAGwARABpAGYAZgBFAHgAdABMAGkAYgBCAC4AZABsAGwAAAAoAAIAAQBMAGUAZwBhAGwAQwBvAHAAeQByAGkAZwBoAHQAAAAgAAAATAASAAEATwByAGkAZwBpAG4AYQBsAEYAaQBsAGUAbgBhAG0AZQAAAFUAbABEAGkAZgBmAEUAeAB0AEwAaQBiAEIALgBkAGwAbAAAADwADgABAFAAcgBvAGQAdQBjAHQATgBhAG0AZQAAAAAAVQBsAEQAaQBmAGYARQB4AHQATABpAGIAQgAAADAABgABAFAAcgBvAGQAdQBjAHQAVgBlAHIAcwBpAG8AbgAAADEALgAwAC4AMAAAADgACAABAEEAcwBzAGUAbQBiAGwAeQAgAFYAZQByAHMAaQBvAG4AAAAxAC4AMAAuADAALgAwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAAwAAABwNQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=', 'base64'),
      'ExtAliasAsm/UnityLab.DiffTest.ExtAliasAsm.asmdef': '{\n  "name": "UnityLab.DiffTest.ExtAliasAsm",\n  "overrideReferences": true,\n  "precompiledReferences": ["UlDiffExtLibA.dll", "UlDiffExtLibB.dll"],\n  "autoReferenced": true\n}\n',
      'ExtAliasAsm/csc.rsp': '@Assets/__DiffTest/ExtAliasAsm/aliases.args\n',
      'ExtAliasAsm/aliases.args': '-r:ExtA=Assets/__DiffTest/ExtAliasAsm/UlDiffExtLibA.dll\n-r:ExtB=Assets/__DiffTest/ExtAliasAsm/UlDiffExtLibB.dll\n',
      'ExtAliasAsm/UseAlias.cs': `// difftest (deleted after the run)
extern alias ExtA;
extern alias ExtB;
using System;
using FileMath = ExtA::LibA.Shared.MathApi;
namespace DiffTest.ExternAliasHeaderRebindHot
{
    extern alias ExtA;
    extern alias ExtB;
    using NsMath = ExtA::LibA.Shared.MathApi;
    public static class AliasRunner
    {
        public static string Run() => FileMath.Calc(5) + "|" + NsMath.Calc(5);
    }
}
`,
    },
    edits: {
      'ExtAliasAsm/UseAlias.cs': (t) => t
        .replace('using FileMath = ExtA::LibA.Shared.MathApi;', 'using FileMath = ExtB::LibB.Shared.MathApi;')
        .replace('using NsMath = ExtA::LibA.Shared.MathApi;', 'using NsMath = ExtB::LibB.Shared.MathApi;'),
    },
    probe: 'DiffTest.ExternAliasHeaderRebindHot.AliasRunner.Run()',
  },
  {
    // F1a (REVIEW-4, phải vá nóng): Constrained call trên struct qua ref T và biến cục bộ T (where T : IMover) ở đường giữ thứ tự không được đóng hộp m thành IMover; và extension cùng tên không chuyển đổi ngầm định không bắt nhầm ở đường đổi thứ tự
    name: 'ParamSwapConstrainedStructInOrderAndUnrelatedHot', line: 17,
    files: {
      'F1ConstrainedHot.cs': ns('ParamSwapConstrainedStructInOrderAndUnrelatedHot', `
    public interface IMover
    {
        void Move(int dx, int dy);
        void Turn(int ax, int ay);
    }
    public struct Walker : IMover
    {
        public int X, Y;
        public void Move(int dx, int dy) { X += dx; Y += dy; }
        public void Turn(int ax, int ay) { X += ax * 10; Y += ay * 10; }
    }
    public class UnrelatedPeer { }
    public static class MoverExt
    {
        public static int Move(this IMover m, string tag, int a, int b) => a + b;
        public static int Turn(this UnrelatedPeer p, int a, int b) => a - b;
    }
    public static class ConstrainedRunner
    {
        static string log = "";
        static int Track(string tag, int v) { log += tag; return v; }
        static void StepRef<T>(T[] arr) where T : IMover { ref T m = ref arr[0]; m.Move(dx: Track("1", 5), dy: Track("2", 9)); }
        static T StepLocal<T>(T m) where T : IMover
        {
            m.Move(dx: Track("3", 4), dy: Track("4", 7));
            return m;
        }
        static void StepUnrel<T>(T[] arr) where T : IMover { ref T m = ref arr[0]; m.Turn(ay: Track("5", 3), ax: Track("6", 2)); }
        public static string Run()
        {
            log = "";
            var arr = new[] { new Walker() };
            StepRef(arr);
            var loc = StepLocal(new Walker());
            StepUnrel(arr);
            return log + "|" + arr[0].X + "," + arr[0].Y + "|" + loc.X + "," + loc.Y;
        }
    }`),
    },
    edits: {
      'F1ConstrainedHot.cs': (t) => t
        .replace('public static int Move(this IMover m, string tag, int a, int b) => a + b;', 'public static int Move(this IMover m, string tag, int b, int a) => a + b;')
        .replace('public static int Turn(this UnrelatedPeer p, int a, int b) => a - b;', 'public static int Turn(this UnrelatedPeer p, int b, int a) => a - b;')
        .replace('Track("1", 5)', 'Track("1", 15)')
        .replace('Track("3", 4)', 'Track("3", 14)')
        .replace('Track("5", 3)', 'Track("5", 13)'),
    },
    probe: 'DiffTest.ParamSwapConstrainedStructInOrderAndUnrelatedHot.ConstrainedRunner.Run()',
  },
  {
    // F1b (REVIEW-4, phải từ chối sang biên dịch đủ): Constrained call r.Move(dy: ..., dx: ...) đảo thứ tự không hằng trên ref T (where T : IMover) không được đóng hộp qua __nr
    name: 'ParamSwapConstrainedStructOutOfOrderRefused', line: 17, wantHot: false,
    wantReason: /struct receiver/i,
    files: {
      'F1ConstrainedRefused.cs': ns('ParamSwapConstrainedStructOutOfOrderRefused', `
    public interface IMover { void Move(int dx, int dy); }
    public struct Walker : IMover
    {
        public int X, Y;
        public void Move(int dx, int dy) { X += dx; Y += dy; }
    }
    public static class MoverExt
    {
        static string log = "";
        static int Track(string tag, int v) { log += tag; return v; }
        public static string Move(this IMover m, string tag, int a, int b)
        {
            static void Step<T>(T[] arr) where T : IMover
            {
                ref T r = ref arr[0];
                r.Move(dy: Track("1", 9), dx: Track("2", 5));
            }
            log = "";
            var arr = new[] { new Walker() };
            Step(arr);
            return tag + ":" + log + ":" + arr[0].X + "," + arr[0].Y + ":" + (a - b);
        }
        public static string Run() => new Walker().Move("ok", 10, 3);
    }`),
    },
    edits: {
      'F1ConstrainedRefused.cs': (t) => t.replace(
        'public static string Move(this IMover m, string tag, int a, int b)',
        'public static string Move(this IMover m, string tag, int b, int a)',
      ),
    },
    probe: 'DiffTest.ParamSwapConstrainedStructOutOfOrderRefused.MoverExt.Run()',
  },
  {
    // F3a (REVIEW-4, phải vá nóng): Lượt 1 thêm hàm dùng trong LINQ / List tiêu thụ ngay (Where(...).ToList(), FindAll, RemoveAll, query .Sum(), foreach), lượt 2 đổi chữ ký, lượt 3 đổi tên
    name: 'AddedMethodLinqAndListImmediateThenSigChangeHot', line: 17,
    files: {
      'F3LinqHot.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
using System.Linq;
namespace DiffTest.AddedMethodLinqAndListImmediateThenSigChangeHot
{
    public class Enemy { public int hp; public Enemy(int h) { hp = h; } }
    public class Squad
    {
        public int Eval() => 0;
        public static string Run() => new Squad().Eval().ToString();
    }
}
`,
    },
    editSteps: [
      {
        edits: {
          'F3LinqHot.cs': (t) => t.replace('public int Eval() => 0;', `bool IsAlive(Enemy e) => e.hp > 0;
        public int Eval()
        {
            var list = new List<Enemy> { new Enemy(10), new Enemy(0), new Enemy(25) };
            var alive = list.Where(e => IsAlive(e)).Select(e => e.hp).ToList();
            int found = list.FindAll(e => IsAlive(e)).Count;
            int qsum = (from e in list where IsAlive(e) select e.hp).Sum();
            int fe = 0;
            foreach (var e in list.Where(x => IsAlive(x))) fe += e.hp;
            list.RemoveAll(e => !IsAlive(e));
            return alive.Count * 1000 + found * 100 + qsum + fe + list.Count;
        }`),
        },
      },
      {
        edits: {
          'F3LinqHot.cs': (t) => t
            .replace('bool IsAlive(Enemy e) => e.hp > 0;', 'static bool IsAlive(Enemy e, int minHp) => e.hp >= minHp;')
            .replaceAll('IsAlive(e)', 'IsAlive(e, 15)')
            .replace('IsAlive(x)', 'IsAlive(x, 15)'),
        },
      },
      {
        edits: {
          'F3LinqHot.cs': (t) => t
            .replace('static bool IsAlive(Enemy e, int minHp) => e.hp >= minHp;', 'bool CanFight(Enemy e, int minHp) => e.hp >= minHp;')
            .replaceAll('IsAlive(', 'CanFight('),
        },
      },
    ],
    probe: 'DiffTest.AddedMethodLinqAndListImmediateThenSigChangeHot.Squad.Run()',
  },
  {
    // F3b (REVIEW-4, đối chứng phải biên dịch đủ): Lambda gọi hàm mới thêm nhưng gán vào field / trả ra / đăng ký event (thoát ra ngoài) -> đổi chữ ký ở lượt 2 phải biên dịch đủ
    name: 'AddedMethodEscapedLambdaFieldReturnEventRefused', line: 17, wantHot: false,
    wantReason: /previously hot-patched signature/i,
    files: {
      'F3EscapedRefused.cs': ns('AddedMethodEscapedLambdaFieldReturnEventRefused', `
    public class Enemy { public int hp; public Enemy(int h) { hp = h; } }
    public class Squad
    {
        public Func<Enemy, bool> SavedPred;
        public event Action<Enemy> OnScan;
        public int hits;
        public Func<Enemy, bool> Capture() => _ => false;
        public int Check(Enemy e)
        {
            hits = 0;
            OnScan?.Invoke(e);
            return (SavedPred != null && SavedPred(e) ? 10 : 0) + hits;
        }
    }
    public static class Hub
    {
        public static Squad S;
        public static Func<Enemy, bool> RetPred;
        public static void Setup() { S = new Squad(); RetPred = null; }
        public static string Run()
        {
            var e = new Enemy(20);
            int a = S.Check(e);
            int b = RetPred != null && RetPred(e) ? 1 : 0;
            return a + "|" + b;
        }
    }`),
    },
    setup: 'DiffTest.AddedMethodEscapedLambdaFieldReturnEventRefused.Hub.Setup(); return 1;',
    editSteps: [
      {
        edits: {
          'F3EscapedRefused.cs': (t) => t.replace(
            'public Func<Enemy, bool> Capture() => _ => false;',
            `bool IsAlive(Enemy e) => e.hp > 0;
        public Func<Enemy, bool> Capture()
        {
            SavedPred = e => IsAlive(e);
            OnScan += e => { if (IsAlive(e)) hits++; };
            return e => IsAlive(e);
        }`,
          ),
        },
        after: 'DiffTest.AddedMethodEscapedLambdaFieldReturnEventRefused.Hub.RetPred = DiffTest.AddedMethodEscapedLambdaFieldReturnEventRefused.Hub.S.Capture(); return 1;',
      },
      {
        edits: {
          'F3EscapedRefused.cs': (t) => t
            .replace('bool IsAlive(Enemy e) => e.hp > 0;', 'bool IsAlive(Enemy e, int minHp) => e.hp >= minHp;')
            .replaceAll('IsAlive(e)', 'IsAlive(e, 15)'),
        },
      },
    ],
    probe: 'DiffTest.AddedMethodEscapedLambdaFieldReturnEventRefused.Hub.Run()',
  },
  {
    // F4a (REVIEW-4): Xóa / đổi không thunk được 5 callback cố định của PlayerInput / PlayerInputManager (OnDeviceLost, OnPlayerJoined...) khi có Send/Broadcast -> biên dịch đủ dù không có trong .inputactions
    name: 'DeclNonThunkPlayerInputFixedMessagesRefused', line: 17, wantHot: false,
    wantReason: /PlayerInput \/ PlayerInputManager.*invokes by name/i,
    files: {
      'PiFixedMsg/DeviceWatcher.cs': ns('DeclNonThunkPlayerInputFixedMessagesRefused', `
    public class DeviceWatcher : UnityEngine.MonoBehaviour
    {
        public int lostCount;
        int OnDeviceLost() { lostCount += 1; return lostCount; }
        public void Step() { OnDeviceLost(); }
    }
    public static class WatcherProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("PiFixedGo");
            try { var w = go.AddComponent<DeviceWatcher>(); w.Step(); return w.lostCount.ToString(); }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }`),
    },
    edits: {
      'PiFixedMsg/DeviceWatcher.cs': (t) => t.replace('int OnDeviceLost() { lostCount += 1; return lostCount; }', 'void OnDeviceLost() { lostCount += 10; }'),
      'PiFixedMsg/Manager.prefab': `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &11400000
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_Enabled: 1
  m_NotificationBehavior: 0
  m_JoinBehavior: 0
`,
    },
    probe: 'DiffTest.DeclNonThunkPlayerInputFixedMessagesRefused.WatcherProbe.Run()',
  },
  {
    // F4b (REVIEW-4): Đổi / xóa On[A-Z]* trên MonoBehaviour khi PlayerInput tham chiếu GUID của .inputactions ngoài vùng đã quét (vd. DefaultInputActions trong PackageCache) -> biên dịch đủ
    name: 'DeclNonThunkPlayerInputUnresolvedGuidRefused', line: 17, wantHot: false,
    wantReason: /outside scanned project sources/i,
    files: {
      'PiUnresGuid/NavActor.cs': ns('DeclNonThunkPlayerInputUnresolvedGuidRefused', `
    public class NavActor : UnityEngine.MonoBehaviour
    {
        public int moves;
        int OnNavigate() { moves += 1; return moves; }
        public void Trigger() { OnNavigate(); }
    }
    public static class NavProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("NavGo");
            try { var n = go.AddComponent<NavActor>(); n.Trigger(); return n.moves.ToString(); }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }`),
    },
    edits: {
      'PiUnresGuid/NavActor.cs': (t) => t.replace('int OnNavigate() { moves += 1; return moves; }', 'void OnNavigate() { moves += 8; }'),
      'PiUnresGuid/PkgInput.prefab': `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &11400000
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_Enabled: 1
  m_Actions: {fileID: -944628639613478452, guid: ca9f5fa95ffab41fb9a615ab714db018, type: 3}
  m_NotificationBehavior: 1
  m_DefaultActionMap: UI
`,
    },
    probe: 'DiffTest.DeclNonThunkPlayerInputUnresolvedGuidRefused.NavProbe.Run()',
  },
  {
    // Nhỏ 1 (REVIEW-4): Có asset dạng nhị phân (không phải YAML text) trong vùng quét khi xóa thành viên của Unity object -> vá nóng kèm ghi chú rõ trong kết quả
    name: 'BinaryAssetSavedCallNoteHot', line: 17,
    wantNote: /binary serialized asset/i,
    files: {
      'BinAssetNote/BinNoteActor.cs': ns('BinaryAssetSavedCallNoteHot', `
    public class BinNoteActor : UnityEngine.MonoBehaviour
    {
        public int val = 3;
        int HelperCalc() => val * 2;
        public int ReadVal() => HelperCalc();
    }
    public static class BinNoteProbe
    {
        public static string Run()
        {
            var go = new UnityEngine.GameObject("BinNoteGo");
            try { var a = go.AddComponent<BinNoteActor>(); return a.ReadVal().ToString(); }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }`),
    },
    edits: {
      'BinAssetNote/BinNoteActor.cs': (t) => t
        .replace('int HelperCalc() => val * 2;', 'void HelperCalc() { val += 10; }')
        .replace('public int ReadVal() => HelperCalc();', 'public int ReadVal() { HelperCalc(); return val; }'),
      'BinAssetNote/BinaryData.playable': Buffer.from([0x00, 0x00, 0x00, 0x14, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x00, 0x16, 0x55, 0x6e, 0x69, 0x74, 0x79, 0x00]),
    },
    probe: 'DiffTest.BinaryAssetSavedCallNoteHot.BinNoteProbe.Run()',
  },
  {
    // Nhỏ 2 (REVIEW-4): So khớp họ hàm đổi tên tham số liên assembly bằng MetaName (không bị lọt bởi RetargetingNamedTypeSymbol khi lời gọi nhảy sang overload không đổi tên ở cùng kiểu gốc)
    name: 'CrossAsmParamRenameFamilyMetaMatchHot', line: 17,
    files: {
      'CrossPrCore/UnityLab.DiffTest.CrossPrCore.asmdef': '{\n  "name": "UnityLab.DiffTest.CrossPrCore",\n  "autoReferenced": true\n}\n',
      'CrossPrCore/ConfigBase.cs': `// difftest (deleted after the run)
namespace DiffTest.CrossAsmParamRenameFamilyMetaMatchHot
{
    public class ConfigBase
    {
        public int Apply(int left, int right) => left * 10 + right;
        public int Apply(int left, int right, int bonus = 100) => left + right + bonus;
        public int SwapOrder(int first, int second) => first * 10 + second;
    }
}
`,
      'CrossPrSub/UnityLab.DiffTest.CrossPrSub.asmdef': '{\n  "name": "UnityLab.DiffTest.CrossPrSub",\n  "references": ["UnityLab.DiffTest.CrossPrCore"],\n  "autoReferenced": true\n}\n',
      'CrossPrSub/ConfigSub.cs': `// difftest (deleted after the run)
namespace DiffTest.CrossAsmParamRenameFamilyMetaMatchHot
{
    public class ConfigSub : ConfigBase
    {
        static string order = "";
        static int Step(string tag, int v) { order += tag; return v; }
        public static string Run()
        {
            order = "";
            var sub = new ConfigSub();
            int shifted = sub.Apply(left: 3, right: 8);
            int reordered = sub.SwapOrder(second: Step("S", 9), first: Step("F", 2));
            return shifted + "|" + order + ":" + reordered;
        }
    }
}
`,
    },
    edits: {
      'CrossPrCore/ConfigBase.cs': (t) => t
        .replace('public int Apply(int left, int right) => left * 10 + right;', 'public int Apply(int left, int altRight) => left * 10 + altRight;')
        .replace('public int SwapOrder(int first, int second) => first * 10 + second;', 'public int SwapOrder(int second, int first) => first * 100 + second;'),
    },
    probe: 'DiffTest.CrossAsmParamRenameFamilyMetaMatchHot.ConfigSub.Run()',
  },
  {
    // Nhỏ 3 (REVIEW-4): Lambda giữ nguyên chữ (Text(o) == Text(n)) nhưng đổi nghĩa (field instance mới che field static lớp cha làm <>c static lambda không detour được) -> từ chối sang biên dịch đủ thay vì chỉ ghi Missed
    name: 'UnchangedLambdaShadowedByNewFieldRefused', line: 17, wantHot: false,
    wantReason: /meaning changed without a text edit/i,
    files: {
      'E5ShadowRefused.cs': ns('UnchangedLambdaShadowedByNewFieldRefused', `
    public class ShadowBase
    {
        protected static int speed = 5;
    }
    public class ShadowDerived : ShadowBase
    {
        public Func<int> Fn;
        public int tag;
        public void Bind()
        {
            tag = 1;
            Fn = () => speed;
        }
    }
    public static class ShadowHub
    {
        public static ShadowDerived D;
        public static void Setup() { D = new ShadowDerived(); D.Bind(); }
        public static string Run() => D.Fn().ToString();
    }`),
    },
    setup: 'DiffTest.UnchangedLambdaShadowedByNewFieldRefused.ShadowHub.Setup(); return 1;',
    edits: {
      'E5ShadowRefused.cs': (t) => t
        .replace('public int tag;', 'int speed = 99;\n        public int tag;')
        .replace('tag = 1;', 'tag = 2;'),
    },
    probe: 'DiffTest.UnchangedLambdaShadowedByNewFieldRefused.ShadowHub.Run()',
  },
  {
    // G2a (REVIEW-5): Method tên Where / First / ForEach của kiểu tự viết (hoặc giống UniRx Observable giữ delegate chạy sau) KHÔNG phải System.Linq.Enumerable / List<T> / Array -> phải đánh dấu slot Escaped và từ chối khi đổi chữ ký ở lượt 2
    name: 'G2FakeLinqAndCustomForEachEscapesRefused', line: 17, wantHot: false,
    wantReason: /previously hot-patched signature.*IsReady/i,
    files: {
      'G2FakeLinq.cs': ns('G2FakeLinqAndCustomForEachEscapesRefused', `
    public class FakeObs<T>
    {
        readonly List<Func<T, bool>> preds = new List<Func<T, bool>>();
        public FakeObs<T> Where(Func<T, bool> p) { preds.Add(p); return this; }
        public FakeObs<T> First() => this;
        public bool Eval(T v) { foreach (var p in preds) if (!p(v)) return false; return true; }
    }
    public class DeferredBag<T>
    {
        public Action<T> Saved;
        public void ForEach(Action<T> act) { Saved = act; }
    }
    public class StreamWatcher
    {
        public FakeObs<int> Obs;
        public DeferredBag<int> Bag;
        public int Hits;
        public void Bind()
        {
            Obs = new FakeObs<int>();
            Bag = new DeferredBag<int>();
        }
        public string Check(int v)
        {
            Hits = 0;
            Bag.Saved?.Invoke(v);
            return Obs.Eval(v) + ":" + Hits;
        }
    }
    public static class StreamHub
    {
        public static StreamWatcher W;
        public static void Setup() { W = new StreamWatcher(); W.Bind(); }
        public static string Run() => W.Check(6) + "|" + W.Check(2);
    }`),
    },
    setup: 'DiffTest.G2FakeLinqAndCustomForEachEscapesRefused.StreamHub.Setup(); return 1;',
    editSteps: [
      {
        wantHot: true,
        afterEval: 'DiffTest.G2FakeLinqAndCustomForEachEscapesRefused.StreamHub.W.Bind(); return 1;',
        edits: {
          'G2FakeLinq.cs': (t) => t
            .replace(
              'Bag = new DeferredBag<int>();',
              'Bag = new DeferredBag<int>();\n            Obs.Where(x => IsReady(x)).First();\n            Bag.ForEach(x => { if (IsReady(x)) Hits += 1; });',
            )
            .replace('public string Check(int v)', 'bool IsReady(int v) => v >= 5;\n        public string Check(int v)'),
        },
      },
      {
        edits: {
          'G2FakeLinq.cs': (t) => t
            .replace('Obs.Where(x => IsReady(x)).First();', 'Obs.Where(x => IsReady(x, 4)).First();')
            .replace('Bag.ForEach(x => { if (IsReady(x)) Hits += 1; });', 'Bag.ForEach(x => { if (IsReady(x, 4)) Hits += 10; });')
            .replace('bool IsReady(int v) => v >= 5;', 'bool IsReady(int v, int min) => v >= min;'),
        },
      },
    ],
    probe: 'DiffTest.G2FakeLinqAndCustomForEachEscapesRefused.StreamHub.Run()',
  },
  {
    // G2b (REVIEW-5): Lambda async truyền vào List<T>.ForEach (phần sau await chạy trễ sau khi ForEach trả về) -> phải đánh dấu slot Escaped và từ chối khi đổi chữ ký ở lượt 2
    name: 'G2AsyncLambdaInListForEachEscapesRefused', line: 17, wantHot: false,
    wantReason: /previously hot-patched signature.*CalcDamage/i,
    files: {
      'G2AsyncLambda.cs': ns('G2AsyncLambdaInListForEachEscapesRefused', `
    public class AsyncBatchRunner
    {
        public System.Threading.Tasks.TaskCompletionSource<bool> Gate;
        public int Total;
        public void StartBatch()
        {
            Gate = new System.Threading.Tasks.TaskCompletionSource<bool>();
            Total = 0;
        }
        public string Finish()
        {
            Gate?.TrySetResult(true);
            return Total.ToString();
        }
    }
    public static class AsyncBatchHub
    {
        public static AsyncBatchRunner R;
        public static void Setup() { R = new AsyncBatchRunner(); R.StartBatch(); }
        public static string Run() => R.Finish();
    }`),
    },
    setup: 'DiffTest.G2AsyncLambdaInListForEachEscapesRefused.AsyncBatchHub.Setup(); return 1;',
    editSteps: [
      {
        wantHot: true,
        afterEval: 'DiffTest.G2AsyncLambdaInListForEachEscapesRefused.AsyncBatchHub.R.StartBatch(); return 1;',
        edits: {
          'G2AsyncLambda.cs': (t) => t
            .replace(
              'Total = 0;',
              'Total = 0;\n            new List<int> { 2, 3 }.ForEach(async e => { await Gate.Task; Total += CalcDamage(e); });',
            )
            .replace('public string Finish()', 'int CalcDamage(int e) => e * 2;\n        public string Finish()'),
        },
      },
      {
        edits: {
          'G2AsyncLambda.cs': (t) => t
            .replace('Total += CalcDamage(e);', 'Total += CalcDamage(e, 10);')
            .replace('int CalcDamage(int e) => e * 2;', 'int CalcDamage(int e, int scale) => e * scale;'),
        },
      },
    ],
    probe: 'DiffTest.G2AsyncLambdaInListForEachEscapesRefused.AsyncBatchHub.Run()',
  },
  {
    // G2c (REVIEW-5): Hàm cục bộ iterator / async gọi trực tiếp (yield / await giữ state machine sống qua các nhịp) -> phải đánh dấu slot Escaped và từ chối khi đổi chữ ký ở lượt 2
    name: 'G2IteratorAndAsyncLocalFnEscapesRefused', line: 17, wantHot: false,
    wantReason: /previously hot-patched signature.*StepDelta/i,
    files: {
      'G2LocalIter.cs': ns('G2IteratorAndAsyncLocalFnEscapesRefused', `
    public class LocalIterDriver
    {
        public System.Collections.IEnumerator Pending;
        public int Acc;
        public void Prepare()
        {
            Acc = 0;
            Pending = null;
        }
        public string AdvanceRest()
        {
            while (Pending != null && Pending.MoveNext()) { }
            return Acc.ToString();
        }
    }
    public static class LocalIterHub
    {
        public static LocalIterDriver D;
        public static void Setup() { D = new LocalIterDriver(); D.Prepare(); }
        public static string Run() => D.AdvanceRest();
    }`),
    },
    setup: 'DiffTest.G2IteratorAndAsyncLocalFnEscapesRefused.LocalIterHub.Setup(); return 1;',
    editSteps: [
      {
        wantHot: true,
        afterEval: 'DiffTest.G2IteratorAndAsyncLocalFnEscapesRefused.LocalIterHub.D.Prepare(); return 1;',
        edits: {
          'G2LocalIter.cs': (t) => t
            .replace(
              'Pending = null;',
              'System.Collections.IEnumerator Co() { Acc += 1; yield return null; Acc += StepDelta(); }\n            Pending = Co();\n            Pending.MoveNext();',
            )
            .replace('public string AdvanceRest()', 'int StepDelta() => 10;\n        public string AdvanceRest()'),
        },
      },
      {
        edits: {
          'G2LocalIter.cs': (t) => t
            .replace('Acc += StepDelta();', 'Acc += StepDelta(50);')
            .replace('int StepDelta() => 10;', 'int StepDelta(int bonus) => 10 + bonus;'),
        },
      },
    ],
    probe: 'DiffTest.G2IteratorAndAsyncLocalFnEscapesRefused.LocalIterHub.Run()',
  },
  {
    // Nhỏ 1 (REVIEW-5): Extension có receiver generic đóng (this List<int>) ở assembly Core đổi tên tham số -> lời gọi đã sửa nums.Fill(from: 2, to: 5) ở assembly Sub chuyển sang bind vào Fill<T>(this IList<T>, int from, int to) thay vì bị bản vá dịch trên DLL Core cũ bind ngược vào List<int>.Fill
    name: 'ClosedGenericExtParamRenameFamilyHot', line: 17,
    files: {
      'ClosedGenCore/UnityLab.DiffTest.ClosedGenCore.asmdef': '{\n  "name": "UnityLab.DiffTest.ClosedGenCore",\n  "autoReferenced": true\n}\n',
      'ClosedGenCore/SpecificListExt.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
namespace DiffTest.ClosedGenericExtParamRenameFamilyHot
{
    public static class SpecificListExt
    {
        public static string Fill(this List<int> nums, int from = 0, int to = 1) => "A:" + nums.Count + ":" + from + ":" + to;
    }
    public static class FallbackListExt
    {
        public static string Fill<T>(this IList<T> nums, int from = 0, int to = 1) => "B:" + typeof(T).Name + ":" + nums.Count + ":" + from + ":" + to;
    }
}
`,
      'ClosedGenSub/UnityLab.DiffTest.ClosedGenSub.asmdef': '{\n  "name": "UnityLab.DiffTest.ClosedGenSub",\n  "references": ["UnityLab.DiffTest.ClosedGenCore"],\n  "autoReferenced": true\n}\n',
      'ClosedGenSub/ClosedGenExtRunner.cs': `// difftest (deleted after the run)
using System.Collections.Generic;
namespace DiffTest.ClosedGenericExtParamRenameFamilyHot
{
    public static class ClosedGenExtRunner
    {
        public static string Run()
        {
            var nums = new List<int> { 7, 8 };
            return nums.Fill(from: 2, to: 5);
        }
    }
}
`,
    },
    edits: {
      'ClosedGenCore/SpecificListExt.cs': (t) => t
        .replace(
          'public static string Fill(this List<int> nums, int from = 0, int to = 1)',
          'public static string Fill(this List<int> nums, int start = 0, int end = 1)',
        )
        .replace('"A:" + nums.Count + ":" + from + ":" + to;', '"A:" + nums.Count + ":" + start + ":" + end;'),
      'ClosedGenSub/ClosedGenExtRunner.cs': (t) => t
        .replace('var nums = new List<int> { 7, 8 };', 'var nums = new List<int> { 7, 8, 9 };'),
    },
    probe: 'DiffTest.ClosedGenericExtParamRenameFamilyHot.ClosedGenExtRunner.Run()',
  },
  {
    // Nhỏ 7 (REVIEW-5): Đường giữ thứ tự khi receiver là struct / tham số kiểu T phải giữ lại đối số kiểu suy ra <U> để không nhảy nhầm sang overload không generic khi bỏ tên đối số
    name: 'ValueRecvGenericInferredTypeArgsNamedHot', line: 17,
    files: {
      'ValRecvGenTargs.cs': ns('ValueRecvGenericInferredTypeArgsNamedHot', `
    public interface IPacker
    {
        string Pack<U>(int tag = 1, U item = default);
        string Pack(int tag, int item);
    }
    public struct BoxPacker : IPacker
    {
        public int Calls;
        public string Pack<U>(int tag = 1, U item = default) { Calls += 1; return "G:" + typeof(U).Name + ":" + tag + ":" + item; }
        public string Pack(int tag, int item) { Calls += 100; return "NG:" + tag + ":" + item; }
    }
    public static class PackerExt
    {
        public static string Pack(this IPacker p, int oldName) => "EXT:" + oldName;
    }
    public static class ValRecvGenRunner
    {
        static string Step<T>(ref T p, int v) where T : IPacker => p.Pack(item: v);
        public static string Run()
        {
            var bp = new BoxPacker();
            string r = Step(ref bp, 42);
            return r + "|calls=" + bp.Calls;
        }
    }`),
    },
    edits: {
      'ValRecvGenTargs.cs': (t) => t
        .replace('public static string Pack(this IPacker p, int oldName) => "EXT:" + oldName;', 'public static string Pack(this IPacker p, int newName) => "EXT:" + newName;')
        .replace('Step(ref bp, 42)', 'Step(ref bp, 77)'),
    },
    probe: 'DiffTest.ValueRecvGenericInferredTypeArgsNamedHot.ValRecvGenRunner.Run()',
  },
  {
    // operator + (string, Foo) mới: "hp:" + foo ở code CHƯA sửa đang là string.Concat, biên dịch đủ sẽ gọi operator mới (không có tên để dò
    // theo chữ) -> Verify.OperatorRebound bắt -> biên dịch đủ
    name: 'OperatorRebindConcat', line: 7, wantHot: false,
    files: {
      'OperatorRebindConcat.cs': ns('OperatorRebindConcat', `
    public class Foo
    {
        public int v = 3;
        public override string ToString() => "foo" + v;
    }
    public static class Use { public static string Run() => "hp:" + new Foo(); }`),
    },
    edits: {
      'OperatorRebindConcat.cs': (t) => t.replace('public int v = 3;', 'public int v = 3;\n        public static string operator +(string s, Foo f) => s + "OP" + f.v;'),
    },
    probe: 'DiffTest.OperatorRebindConcat.Use.Run()',
  },
  {
    // lớp con thêm operator + che operator của lớp cha: d1 + d2 ở code chưa sửa đổi sang operator mới khi biên dịch đủ -> biên dịch đủ
    name: 'OperatorRebindDerived', line: 7, wantHot: false,
    files: {
      'OperatorRebindDerived.cs': ns('OperatorRebindDerived', `
    public class Base
    {
        public int v;
        public static Base operator +(Base a, Base b) => new Base { v = a.v + b.v };
    }
    public class Derived : Base { }
    public static class Use
    {
        public static string Run()
        {
            var d1 = new Derived { v = 2 }; var d2 = new Derived { v = 5 };
            Base r = d1 + d2;
            return r.v.ToString();
        }
    }`),
    },
    edits: {
      'OperatorRebindDerived.cs': (t) => t.replace('public class Derived : Base { }', 'public class Derived : Base\n    {\n        public static Derived operator +(Derived a, Derived b) => new Derived { v = a.v * b.v * 100 };\n    }'),
    },
    probe: 'DiffTest.OperatorRebindDerived.Use.Run()',
  },
  {
    // explicit operator long mới khi đã có implicit int: (long)m ở code chưa sửa đổi đích khi biên dịch đủ -> biên dịch đủ
    name: 'OperatorRebindExplicit', line: 7, wantHot: false,
    files: {
      'OperatorRebindExplicit.cs': ns('OperatorRebindExplicit', `
    public class Money
    {
        public int v = 4;
        public static implicit operator int(Money m) => m.v;
    }
    public static class Use { public static string Run() => ((long)new Money()).ToString(); }`),
    },
    edits: {
      'OperatorRebindExplicit.cs': (t) => t.replace('public static implicit operator int(Money m) => m.v;', 'public static implicit operator int(Money m) => m.v;\n        public static explicit operator long(Money m) => m.v * 1000L;'),
    },
    probe: 'DiffTest.OperatorRebindExplicit.Use.Run()',
  },
  {
    // xóa operator của lớp con: d1 + d2 ở code chưa sửa (IL cũ gọi thẳng operator đã xóa) sẽ gọi operator của lớp cha -> biên dịch đủ
    name: 'OperatorRemoved', line: 7, wantHot: false,
    files: {
      'OperatorRemoved.cs': ns('OperatorRemoved', `
    public class Base
    {
        public int v;
        public static Base operator +(Base a, Base b) => new Base { v = a.v + b.v };
    }
    public class Derived : Base
    {
        public static Derived operator +(Derived a, Derived b) => new Derived { v = a.v * b.v * 100 };
    }
    public static class Use
    {
        public static string Run()
        {
            var d1 = new Derived { v = 2 }; var d2 = new Derived { v = 5 };
            Base r = d1 + d2;
            return r.v.ToString();
        }
    }`),
    },
    edits: {
      'OperatorRemoved.cs': (t) => t.replace('        public static Derived operator +(Derived a, Derived b) => new Derived { v = a.v * b.v * 100 };\n', ''),
    },
    probe: 'DiffTest.OperatorRemoved.Use.Run()',
  },
  {
    // chỉ sửa thân hàm (đường nhanh, không kiểm nhanh) ở assembly B, gọi Util.Log("x") của assembly A có internal Log(string) cạnh public
    // Log(object): bản vá (bỏ kiểm quyền truy cập) sẽ chọn bản internal, Unity chọn bản public -> BodyRewriter.CheckAccess chặn -> biên dịch đủ
    name: 'InternalCrossAsm', line: 6, wantHot: false,
    files: {
      'InternalCrossCore/UnityLab.DiffTest.InternalCore.asmdef': '{\n  "name": "UnityLab.DiffTest.InternalCore",\n  "autoReferenced": true\n}\n',
      'InternalCrossCore/InternalUtil.cs': ns('InternalCrossAsm', `
    public static class Util
    {
        public static string Log(object o) => "obj:" + o;
        internal static string Log(string s) => "str:" + s;
    }`),
      'InternalCrossCaller/UnityLab.DiffTest.InternalCaller.asmdef': '{\n  "name": "UnityLab.DiffTest.InternalCaller",\n  "references": ["UnityLab.DiffTest.InternalCore"],\n  "autoReferenced": true\n}\n',
      'InternalCrossCaller/InternalCaller.cs': ns('InternalCrossAsm', `
    public static class Caller { public static string Run() => "0"; }`),
    },
    edits: {
      'InternalCrossCaller/InternalCaller.cs': (t) => t.replace('public static string Run() => "0";', 'public static string Run() => Util.Log("x");'),
    },
    probe: 'DiffTest.InternalCrossAsm.Caller.Run()',
  },
  {
    // như trên nhưng assembly A cho B [InternalsVisibleTo]: Unity cũng chọn bản internal -> vẫn vá nóng (GivesAccessTo)
    name: 'InternalCrossAsmIvt', line: 6,
    files: {
      'InternalIvtCore/UnityLab.DiffTest.IvtCore.asmdef': '{\n  "name": "UnityLab.DiffTest.IvtCore",\n  "autoReferenced": true\n}\n',
      'InternalIvtCore/IvtFriends.cs': '// difftest (deleted after the run)\n[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UnityLab.DiffTest.IvtCaller")]\n',
      'InternalIvtCore/IvtUtil.cs': ns('InternalCrossAsmIvt', `
    public static class Util
    {
        public static string Log(object o) => "obj:" + o;
        internal static string Log(string s) => "str:" + s;
    }`),
      'InternalIvtCaller/UnityLab.DiffTest.IvtCaller.asmdef': '{\n  "name": "UnityLab.DiffTest.IvtCaller",\n  "references": ["UnityLab.DiffTest.IvtCore"],\n  "autoReferenced": true\n}\n',
      'InternalIvtCaller/IvtCaller.cs': ns('InternalCrossAsmIvt', `
    public static class Caller { public static string Run() => "0"; }`),
    },
    edits: {
      'InternalIvtCaller/IvtCaller.cs': (t) => t.replace('public static string Run() => "0";', 'public static string Run() => Util.Log("x");'),
    },
    probe: 'DiffTest.InternalCrossAsmIvt.Caller.Run()',
  },
  // --- Phase 4: Safe Inspector attributes, { get; } / { get; init; } auto-props, auto<->body prop convert, struct sig & : this(...), new class ctor, static generic redirect, IEnumerator Start(), enum append guard ---
  {
    name: 'SafeInspectorAttrsHot', line: 18,
    files: {
      'SafeAttrs.cs': ns('SafeInspectorAttrsHot', `
    public class AttrTarget : UnityEngine.MonoBehaviour
    {
        public float speed = 5f;
        public int Calc(int x) => x + (int)speed;
    }`),
    },
    edits: {
      'SafeAttrs.cs': (t) => t
        .replace('public float speed = 5f;', '[UnityEngine.Header("Move")][UnityEngine.Range(0f, 20f)][UnityEngine.Tooltip("Run speed")][UnityEngine.Space(4)] public float speed = 5f;\n        [UnityEngine.Header("Extra")][UnityEngine.Range(0, 10)] public int bonus = 3;')
        .replace('public int Calc(int x) => x + (int)speed;', '[System.Obsolete("v2")] public int Calc(int x) => x * 2 + (int)speed + bonus;'),
    },
    probe: 'var go = new UnityEngine.GameObject("difftest-attrs"); var c = go.AddComponent<DiffTest.SafeInspectorAttrsHot.AttrTarget>(); var r = c.Calc(4).ToString(); UnityEngine.Object.DestroyImmediate(go); return r;',
  },
  {
    name: 'AutoPropGetOnlyAndInitHot', line: 18,
    files: {
      'AutoGetOnly.cs': ns('AutoPropGetOnlyAndInitHot', `
    public class Item
    {
        public int Base;
        public Item(int b) { Base = b; }
        public string Show() => Base.ToString();
    }`),
    },
    edits: {
      'AutoGetOnly.cs': (t) => t
        .replace('public int Base;', 'public int Base;\n        public int Fixed { get; } = 7;\n        public int CtorVal { get; }\n        public int InitVal { get; init; }')
        .replace('public Item(int b) { Base = b; }', 'public Item(int b) { Base = b; CtorVal = b * 3; InitVal = b + 1; }')
        .replace('public string Show() => Base.ToString();', 'public string Show() => Base + "|" + Fixed + "|" + CtorVal + "|" + InitVal;'),
    },
    probe: 'new DiffTest.AutoPropGetOnlyAndInitHot.Item(4).Show()',
  },
  {
    name: 'AutoBodyPropConvertHot', line: 18,
    files: {
      'AutoBodyConv.cs': ns('AutoBodyPropConvertHot', `
    public class Gauge
    {
        int raw = 2;
        public int Level { get; set; }
        public int Score => raw * 5;
        public string Run() { Level = 4; return Level + "|" + Score; }
    }`),
    },
    edits: {
      'AutoBodyConv.cs': (t) => t
        .replace('public int Level { get; set; }', 'int _lv;\n        public int Level { get => _lv * 10; set => _lv = value + 1; }')
        .replace('public int Score => raw * 5;', 'public int Score { get; set; } = 9;')
        .replace('public string Run() { Level = 4; return Level + "|" + Score; }', 'public string Run() { Level = 4; Score += 3; return Level + "|" + Score; }'),
    },
    probe: 'new DiffTest.AutoBodyPropConvertHot.Gauge().Run()',
  },
  {
    name: 'StructSigAndCtorThisHot', line: 18,
    files: {
      'StructUpgrade.cs': ns('StructSigAndCtorThisHot', `
    public struct Counter
    {
        public int A, B;
        public Counter(int a, int b) { A = a; B = b; }
        public Counter(int a) : this(a, 1) { }
        public int Bump(int d) { A += d; return A + B; }
    }
    public static class UseCounter
    {
        public static string Run() { var c = new Counter(2); var r = c.Bump(3); return r + "|" + c.A + "|" + c.B; }
    }`),
    },
    edits: {
      'StructUpgrade.cs': (t) => t
        .replace('public Counter(int a) : this(a, 1) { }', 'public Counter(int a) : this(a, 10) { A += 1; }')
        .replace('public int Bump(int d) { A += d; return A + B; }', 'public long Bump(int d) { A += d * 2; return (long)(A + B); }'),
    },
    probe: 'DiffTest.StructSigAndCtorThisHot.UseCounter.Run()',
  },
  {
    name: 'NewClassCtorHot', line: 18,
    files: {
      'NewCtor.cs': ns('NewClassCtorHot', `
    public class Mob
    {
        public int Hp = 5;
        public int Armor;
        public Mob(int hp) { Hp = hp; }
        public static string Run() => new Mob(10).Hp.ToString();
    }`),
    },
    edits: {
      'NewCtor.cs': (t) => t
        .replace('public Mob(int hp) { Hp = hp; }', 'public Mob(int hp) { Hp = hp; }\n        public Mob(int hp, int armor) : this(hp) { Armor = armor; }')
        .replace('public static string Run() => new Mob(10).Hp.ToString();', 'public static string Run() { var m = new Mob(12, 7); return m.Hp + "|" + m.Armor; }'),
    },
    probe: 'DiffTest.NewClassCtorHot.Mob.Run()',
  },
  {
    name: 'GenericStaticRedirectHot', line: 18,
    files: {
      'GenStatic.cs': ns('GenericStaticRedirectHot', `
    public static class BoxUtil<T>
    {
        public static string Tag(T v) => typeof(T).Name + ":" + v;
    }
    public static class UseGenStatic
    {
        public static string Run() => BoxUtil<int>.Tag(3) + "|" + BoxUtil<string>.Tag("ok");
    }`),
    },
    edits: {
      'GenStatic.cs': (t) => t
        .replace('=> typeof(T).Name + ":" + v;', '=> typeof(T).Name + "=" + v + "!";'),
    },
    probe: 'DiffTest.GenericStaticRedirectHot.UseGenStatic.Run()',
  },
  {
    name: 'CoroutineStartMsgHot', line: 18, play: 'during', frames: 4,
    files: {
      'CoStart.cs': ns('CoroutineStartMsgHot', `
    public class CoRunner : UnityEngine.MonoBehaviour
    {
        public static int Stage;
    }`),
    },
    edits: {
      'CoStart.cs': (t) => t
        .replace('public static int Stage;', 'public static int Stage;\n        System.Collections.IEnumerator Start() { Stage = 1; yield return null; Stage = 2; }'),
    },
    setup: 'DiffTest.CoroutineStartMsgHot.CoRunner.Stage = 0; var go = new UnityEngine.GameObject("difftest-costart"); go.AddComponent<DiffTest.CoroutineStartMsgHot.CoRunner>(); return 1;',
    probe: 'DiffTest.CoroutineStartMsgHot.CoRunner.Stage.ToString()',
  },
  {
    name: 'EnumAppendObservedRefused', line: 18, wantHot: false,
    wantReason: /changed enum.*reads its names/i,
    files: {
      'EnumAppObs.cs': ns('EnumAppendObservedRefused', `
    public enum Phase { Init, Play }
    public static class UsePhase { public static string Run() => Phase.Play.ToString(); }`),
    },
    edits: {
      'EnumAppObs.cs': (t) => t
        .replace('public enum Phase { Init, Play }', 'public enum Phase { Init, Play, End }')
        .replace('Phase.Play.ToString()', 'Phase.End.ToString()'),
    },
    probe: 'DiffTest.EnumAppendObservedRefused.UsePhase.Run()',
  },
  // ---------- Round 3 (R3-2) ----------
  {
    name: 'StructStaticAndConstAddHot', line: 19,
    files: {
      'StructStatic.cs': ns('StructStaticAndConstAddHot', `
    public struct Vec2i
    {
        public int X, Y;
        public static int Offset = 2;
        public int Score() => X + Y + Offset;
    }
    public static class UseVec2i
    {
        public static string Run() { var v = new Vec2i { X = 3, Y = 4 }; return v.Score().ToString(); }
    }`),
    },
    edits: {
      'StructStatic.cs': (t) => t
        .replace('public static int Offset = 2;', 'public const int Scale = 10;\n        public static int Offset = 5;\n        public static int Extra = 7;\n        public static int Bias { get; set; } = 3;')
        .replace('public int Score() => X + Y + Offset;', 'public int Score() { Bias += 1; return (X + Y) * Scale + Offset + Extra + Bias; }'),
    },
    probe: 'DiffTest.StructStaticAndConstAddHot.UseVec2i.Run()',
  },
  {
    name: 'AddedMethodInternalSigHot', line: 19,
    files: {
      'InternalSig.cs': ns('AddedMethodInternalSigHot', `
    internal class SecretPayload { public int V; }
    public class Service
    {
        private enum Mode { Fast = 1, Turbo = 4 }
        private class Entry { public int N; }
        public string Run() => "old";
    }`),
    },
    edits: {
      'InternalSig.cs': (t) => t
        .replace('public string Run() => "old";',
          'private Entry Build(SecretPayload p, Mode m) => new Entry { N = p.V * (int)m };\n' +
          '        private Mode NextMode(Mode m) => m == Mode.Fast ? Mode.Turbo : Mode.Fast;\n' +
          '        private SecretPayload Cached { get => new SecretPayload { V = 9 }; }\n' +
          '        public string Run() { var e = Build(Cached, NextMode(Mode.Fast)); return e.N.ToString(); }'),
    },
    probe: 'new DiffTest.AddedMethodInternalSigHot.Service().Run()',
  },
  {
    name: 'OverrideVirtualPropHot', line: 19,
    files: {
      'VirtProp.cs': ns('OverrideVirtualPropHot', `
    public class BaseUnit
    {
        protected int raw = 10;
        public virtual int Power { get => raw; set { raw = value; } }
        public virtual int Label => 1;
    }
    public class HeroUnit : BaseUnit { }
    public static class UseUnit
    {
        public static string Run()
        {
            BaseUnit b = new BaseUnit();
            BaseUnit h = new HeroUnit();
            h.Power = 20;
            return b.Power + "|" + b.Label + "|" + h.Power + "|" + h.Label;
        }
    }`),
    },
    edits: {
      'VirtProp.cs': (t) => t
        .replace('public class HeroUnit : BaseUnit { }',
          'public class HeroUnit : BaseUnit { public override int Power { get => base.Power + 5; set { base.Power = value * 2; } } public override int Label => base.Label + 9; }'),
    },
    probe: 'DiffTest.OverrideVirtualPropHot.UseUnit.Run()',
  },
  {
    name: 'CrossAsmOverrideHot', line: 19,
    files: {
      'CrossOvBase/UnityLab.DiffTest.CrossOvBase.asmdef': '{\n  "name": "UnityLab.DiffTest.CrossOvBase",\n  "autoReferenced": true\n}\n',
      'CrossOvBase/BaseCalc.cs': ns('CrossAsmOverrideHot', `
    public class BaseCalc
    {
        public virtual int Compute(int x) => x + 1;
        public virtual int Factor => 2;
    }`),
      'CrossOvSub/UnityLab.DiffTest.CrossOvSub.asmdef': '{\n  "name": "UnityLab.DiffTest.CrossOvSub",\n  "references": ["UnityLab.DiffTest.CrossOvBase"],\n  "autoReferenced": true\n}\n',
      'CrossOvSub/SubCalc.cs': ns('CrossAsmOverrideHot', `
    public class SubCalc : BaseCalc { }
    public static class UseCrossOv
    {
        public static string Run()
        {
            BaseCalc b = new BaseCalc();
            BaseCalc s = new SubCalc();
            return b.Compute(4) + "|" + b.Factor + "|" + s.Compute(4) + "|" + s.Factor;
        }
    }`),
    },
    edits: {
      'CrossOvSub/SubCalc.cs': (t) => t
        .replace('public class SubCalc : BaseCalc { }',
          'public class SubCalc : BaseCalc { public override int Compute(int x) => base.Compute(x) * 10; public override int Factor => base.Factor + 5; }'),
    },
    probe: 'DiffTest.CrossAsmOverrideHot.UseCrossOv.Run()',
  },
  {
    name: 'FirstClassCtorAndGenHelperHot', line: 19,
    files: {
      'FirstCtorGen.cs': ns('FirstClassCtorAndGenHelperHot', `
    public class PlainItem
    {
        public int Id = 1;
        public int Bonus;
    }
    public class BoxHolder<T>
    {
        public T Val;
        public string Describe() => Val.ToString();
    }
    public static class UseFirstCtorGen
    {
        public static string Run()
        {
            var p = new PlainItem();
            var b = new BoxHolder<int> { Val = 7 };
            return p.Id + "|" + p.Bonus + "|" + b.Describe();
        }
    }`),
    },
    edits: {
      'FirstCtorGen.cs': (t) => t
        .replace('public int Bonus;', 'public int Bonus;\n        public PlainItem() { Bonus = 3; }\n        public PlainItem(int bonus) { Bonus = bonus; }')
        .replace('public string Describe() => Val.ToString();', 'private string FormatVal(T v, int mul) => v.ToString() + "x" + mul;\n        public string Describe() => FormatVal(Val, 3);')
        .replace('var p = new PlainItem();', 'var p = new PlainItem(); var p2 = new PlainItem(9);')
        .replace('return p.Id + "|" + p.Bonus + "|" + b.Describe();', 'return p.Id + "|" + p.Bonus + "|" + p2.Bonus + "|" + b.Describe();'),
    },
    probe: 'DiffTest.FirstClassCtorAndGenHelperHot.UseFirstCtorGen.Run()',
  },
  {
    name: 'ExpandedSafeAttrsHot', line: 19,
    files: {
      'SafeAttrsR3.cs': ns('ExpandedSafeAttrsHot', `
    public class AttrTarget
    {
        public int Val = 1;
        public int Read() => Val;
    }`),
    },
    edits: {
      'SafeAttrsR3.cs': (t) => t
        .replace('public class AttrTarget', '[System.Diagnostics.DebuggerDisplay("Val={Val}")]\n    [UnityEngine.HelpURL("https://example.com")]\n    public class AttrTarget')
        .replace('public int Read() => Val;', '[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0001")]\n        public int Read() => Val + 41;'),
    },
    probe: 'new DiffTest.ExpandedSafeAttrsHot.AttrTarget().Read().ToString()',
  },
  // --- Round 4 (line 20): x64 ABI-swap struct returning struct > 8B, [MetadataUpdateHandler], live coroutine MoveNext() ---
  {
    name: 'StructReturnBigStructHot', line: 20,
    files: {
      'StructBigRet.cs': ns('StructReturnBigStructHot', `
    public struct Big4 { public int A, B, C, D; }
    public struct CounterStruct
    {
        public int Seed;
        public Big4 Build(int k, int m)
        {
            Seed += k;
            return new Big4 { A = Seed, B = k, C = m, D = Seed + k + m };
        }
        public UnityEngine.Vector3 Shift(float dx, float dy, float dz)
        {
            Seed += 1;
            return new UnityEngine.Vector3(Seed + dx, dy, dz);
        }
        public static string Run()
        {
            var s = new CounterStruct { Seed = 10 };
            var b = s.Build(3, 7);
            var v = s.Shift(1f, 2f, 3f);
            return $"{s.Seed}|{b.A},{b.B},{b.C},{b.D}|{(int)v.x},{(int)v.y},{(int)v.z}";
        }
    }`),
    },
    edits: {
      'StructBigRet.cs': (t) => t
        .replace('Seed += k;', 'Seed += k * 2;')
        .replace('D = Seed + k + m', 'D = Seed * 10 + k + m')
        .replace('new UnityEngine.Vector3(Seed + dx, dy, dz)', 'new UnityEngine.Vector3(Seed + dx + 5f, dy * 2f, dz + 1f)'),
    },
    probe: 'DiffTest.StructReturnBigStructHot.CounterStruct.Run()',
  },
  {
    // Regression test for Win64 ABI: struct instance methods returning 1B/2B/4B/8B structs return in RAX (no sret swap)
    name: 'StructReturnSmallStructHot', line: 20,
    files: {
      'StructSmallRet.cs': ns('StructReturnSmallStructHot', `
    public struct S1 { public byte B; }
    public struct S2 { public short V; }
    public struct SmallHolder
    {
        public int Acc;
        public S1 Make1(byte k) { Acc += k; return new S1 { B = (byte)(Acc + k) }; }
        public S2 Make2(short k) { Acc += k; return new S2 { V = (short)(Acc + k) }; }
        public UnityEngine.Color32 Make4(byte r, byte g) { Acc += r; return new UnityEngine.Color32(r, g, (byte)Acc, 255); }
        public UnityEngine.Vector2 Make8(float dx, float dy) { Acc += 1; return new UnityEngine.Vector2(Acc + dx, dy); }
        public static string Run()
        {
            var h = new SmallHolder { Acc = 5 };
            var a = h.Make1(2);
            var b = h.Make2(3);
            var c = h.Make4(4, 9);
            var d = h.Make8(1f, 6f);
            return $"{h.Acc}|{a.B}|{b.V}|{c.r},{c.g},{c.b}|{(int)d.x},{(int)d.y}";
        }
    }`),
    },
    edits: {
      'StructSmallRet.cs': (t) => t
        .replace('Acc += k; return new S1 { B = (byte)(Acc + k) };', 'Acc += k * 2; return new S1 { B = (byte)(Acc + k + 1) };')
        .replace('Acc += k; return new S2 { V = (short)(Acc + k) };', 'Acc += k * 3; return new S2 { V = (short)(Acc + k + 2) };')
        .replace('new UnityEngine.Color32(r, g, (byte)Acc, 255)', 'new UnityEngine.Color32((byte)(r + 1), g, (byte)(Acc + 3), 255)')
        .replace('new UnityEngine.Vector2(Acc + dx, dy)', 'new UnityEngine.Vector2(Acc + dx + 10f, dy * 2f)'),
    },
    probe: 'DiffTest.StructReturnSmallStructHot.SmallHolder.Run()',
  },
  {
    name: 'MetadataUpdateHandlerHot', line: 20,
    files: {
      'MetaHandlerR4.cs': `// difftest (deleted after the run)
using System;
[assembly: DiffTest.MetadataUpdateHandlerHot.MetadataUpdateHandlerAttribute(typeof(DiffTest.MetadataUpdateHandlerHot.MyMetaHandler))]
namespace DiffTest.MetadataUpdateHandlerHot
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class MetadataUpdateHandlerAttribute : Attribute
    {
        public Type HandlerType { get; }
        public MetadataUpdateHandlerAttribute(Type handlerType) { HandlerType = handlerType; }
    }
    public static class MyMetaHandler
    {
        public static int Cleared, Updated;
        public static void ClearCache(Type[] types) { Cleared += types != null ? types.Length : 0; }
        public static void UpdateApplication(Type[] types) { Updated += types != null ? types.Length : 0; }
    }
    public static class TargetSvc
    {
        public static int Value() => 1;
    }
}
`,
    },
    edits: {
      'MetaHandlerR4.cs': (t) => t.replace('public static int Value() => 1;', 'public static int Value() => 99;'),
    },
    probe: 'DiffTest.MetadataUpdateHandlerHot.TargetSvc.Value().ToString()',
    hotCheck: '(DiffTest.MetadataUpdateHandlerHot.MyMetaHandler.Cleared > 0 && DiffTest.MetadataUpdateHandlerHot.MyMetaHandler.Updated > 0).ToString()',
    hotExpect: /^True$/,
  },
  {
    name: 'CoroutineMoveNextHot', line: 20, play: 'during', frames: 5,
    files: {
      'LiveCoroR4.cs': ns('CoroutineMoveNextHot', `
    public class LiveCoroHost : UnityEngine.MonoBehaviour
    {
        public static LiveCoroHost Inst;
        public int Acc;
        public int Step = 1;
        public bool Running = true;
        public System.Collections.IEnumerator Ticker()
        {
            while (Running)
            {
                Acc += Step;
                yield return null;
            }
        }
    }`),
    },
    setup: 'var go = new UnityEngine.GameObject("LiveCoroR4"); var h = go.AddComponent<DiffTest.CoroutineMoveNextHot.LiveCoroHost>(); DiffTest.CoroutineMoveNextHot.LiveCoroHost.Inst = h; h.StartCoroutine(h.Ticker()); return 1;',
    edits: {
      'LiveCoroR4.cs': (t) => t.replace('Acc += Step;', 'Acc += Step * 100;'),
    },
    after: 'DiffTest.CoroutineMoveNextHot.LiveCoroHost.Inst.Acc = 0; return 1;',
    probe: '(DiffTest.CoroutineMoveNextHot.LiveCoroHost.Inst.Acc >= 100).ToString()',
  },
  {
    name: 'BaseReturnBigStructHot', line: 21,
    files: {
      'BaseBigStructR5.cs': ns('BaseReturnBigStructHot', `
    public struct BigBox { public int X, Y, Z, W, U, V; }
    public class BaseGeo
    {
        public virtual UnityEngine.Vector3 GetOffset(int k) => new UnityEngine.Vector3(k, k + 1, k + 2);
        public virtual BigBox MakeBox(int seed, ref int touched)
        {
            touched += 1;
            return new BigBox { X = seed, Y = seed + 1, Z = seed + 2, W = seed + 3, U = seed + 4, V = seed + 5 };
        }
        public virtual UnityEngine.Bounds Area => new UnityEngine.Bounds(new UnityEngine.Vector3(1f, 2f, 3f), new UnityEngine.Vector3(4f, 6f, 8f));
    }
    public class ChildGeo : BaseGeo
    {
        public override UnityEngine.Vector3 GetOffset(int k) => base.GetOffset(k) + new UnityEngine.Vector3(10f, 0f, 0f);
        public override BigBox MakeBox(int seed, ref int touched)
        {
            var b = base.MakeBox(seed, ref touched);
            b.V += 1;
            return b;
        }
        public override UnityEngine.Bounds Area
        {
            get
            {
                var a = base.Area;
                a.Expand(1f);
                return a;
            }
        }
        public static string Run()
        {
            var c = new ChildGeo();
            int t = 0;
            var v = c.GetOffset(2);
            var b = c.MakeBox(5, ref t);
            var a = c.Area;
            return $"{(int)v.x},{(int)v.y},{(int)v.z}|{b.X},{b.V},{t}|{(int)a.size.x},{(int)a.size.y}";
        }
    }`),
    },
    edits: {
      'BaseBigStructR5.cs': (t) => t
        .replace('new UnityEngine.Vector3(10f, 0f, 0f)', 'new UnityEngine.Vector3(20f, 5f, 1f)')
        .replace('b.V += 1;', 'b.V += 100; touched += 10;')
        .replace('a.Expand(1f);', 'a.Expand(4f);'),
    },
    probe: 'DiffTest.BaseReturnBigStructHot.ChildGeo.Run()',
  },
];

