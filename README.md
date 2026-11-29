# ScreenSteps

ASP.NET Web FormsのASPXを入口に、画面で使う自作C#の依存関係をメンバー単位で抽出する、C#製コンソールアプリです。対象アプリを実行せず、Roslynでソースを解析します。

出力は `summary.csv` と画面ごとの `*.aspx.txt` の2種類です。参照されるクラス・メソッドの `/// <summary>`、通常コメント、属性はテキストに残します。CSVには設定した行数に加えて、空行・コメント込み／除外の両方の行数を常に出力します。

## ビルドと実行

ツールのターゲットは **.NET Framework 4.8.1** です。Windowsと.NET Framework 4.8.1ランタイムが必要です。この版の解析ライブラリはRoslyn 5.12を固定しており、**Visual Studio / Build ToolsのMSBuild 18.7以降**を利用します。検証環境はVisual Studio 2026のMSBuild 18.10です。対象アプリのターゲティングパック、Web開発用ターゲット、参照DLL、復元済みのNuGetパッケージも必要です。

ソースからビルドする場合:

```powershell
dotnet build .\ScreenSteps.sln -c Release
```

実行ファイルは `src\ScreenSteps\bin\Release\net481\ScreenSteps.exe` です。配布・移動時は **net481フォルダ全体**をコピーしてください。`BuildHost-net472` などのサブフォルダも必要です。

```powershell
$exe = '.\src\ScreenSteps\bin\Release\net481\ScreenSteps.exe'

# 画面を1つ指定
& $exe --solution 'C:\src\App.sln' --page 'C:\src\Web\Search.aspx' --out 'C:\result'

# 複数の画面を指定
& $exe --solution 'C:\src\App.sln' --page 'C:\src\Web\Search.aspx' --page 'C:\src\Web\Edit.aspx' --out 'C:\result'

# フォルダ以下の全ASPXを指定
& $exe --solution 'C:\src\App.sln' --directory 'C:\src\Web\Screens' --recursive --out 'C:\result'
```

`--solution` を省略すると、最初のASPXの親フォルダから上位へ `.sln` を探します。候補が複数ある場合は明示指定が必要です。ASPX・出力先などの相対パスは、コマンドを実行したフォルダを基準にします。

## 引数

| 引数 | 内容・既定値 |
|---|---|
| `--solution PATH` | 解析対象の.sln |
| `--page PATH` | ASPX。複数指定可能 |
| `--directory PATH` | ASPXを探すフォルダ。複数指定可能 |
| `--recursive` | フォルダを再帰探索 |
| `--out PATH` | 出力フォルダ。既定: `result` |
| `--line-mode code` | 空行・コメントだけの行を除いた行数を主指標にする。既定値 |
| `--line-mode physical` | 空行・コメントを含む行数を主指標にする |
| `--exclude-pattern PATTERN` | 出力・行数から除外。複数指定可能。`*`, `?`, `**` に対応 |
| `--include-generated` | 既定で除外する生成ファイルを含める |
| `--include-app-common` | Global.asax・登録された自作HTTPモジュールを含める |
| `--include-css` | ローカルCSSと、その引用符付きの@import先を含める |
| `--bindings PATH` | 動的参照・DI・DTO・DLLソースなどの補足JSON |
| `--configuration NAME` | 対象のビルド構成。既定: `Debug` |
| `--platform NAME` | 対象のプラットフォーム。既定: `AnyCPU` |
| `--encoding auto` | BOM優先、UTF-8として不正な場合にShift_JISを使用。既定値 |
| `--encoding NAME` | `shift_jis` などの入力文字コードを指定。BOMがあればBOMを優先 |
| `--msbuild PATH` | MSBuildのDLLがあるフォルダを指定 |
| `--help` | 使用方法を表示 |

例: 特定フォルダやファイルをさらに除外する場合:

```powershell
& $exe --solution 'C:\src\App.sln' --page 'C:\src\Web\Search.aspx' `
  --exclude-pattern '**/Generated/**' --exclude-pattern '*.designer.cs' --out 'C:\result'
```

既定の生成ファイル除外は `*.designer.cs`, `*.g.cs`, `*.g.i.cs` です。大文字・小文字は区別しません。`--include-generated` は既定の除外を解除しますが、明示した `--exclude-pattern` は引き続き有効です。

**除外は出力・行数に対する設定です。** 型の解決や、生成コードから手書きpartialクラスへの呼び出しを調べるため、除外ファイルも解析には利用します。Global.asaxのDI登録も、共通コード自体を出力せずに参照先の解決に利用します。bin・obj・.git・.tools・.vs・node_modules・packagesの探索とフォルダのジャンクション再帰は省きます。

## 出力順と内容

```text
result/
  summary.csv
  screens/
    Screens/
      Search.aspx.txt
      Edit.aspx.txt
```

画面別TXTの順番:

1. 対象ASPXの原文全体
2. ASPXのコードビハインドから必要なC#メンバー
3. マスターとそのコードビハインド（親マスターも対象）
4. 使用するユーザーコントロールとそのコードビハインド
5. 自作DLLプロジェクトなど、依存先のC#メンバー
6. オプションで追加したアプリ共通コード・CSS

各ソースの前に元ファイル名と参照理由を記録します。C#は元の並び、namespace、クラス宣言、using、コメントを保ち、未使用メンバーを取り除きます。ファイル内で同じメンバーを何回呼んでも出力は1回です。対象ビルド構成で無効なC#のプリプロセッサ分岐は除きます。

ASPX等に直接書かれたstyle・script・サーバーコードはそのまま残します。リンク先のCSSは既定で読み込みません。外部JavaScript、JavaScript経由の別API、DB内のストアド・テーブル定義などは追跡しません。自作C#のDAO・SQL文字列・Oracle呼び出しコードは通常のC#として対象です。

外部製品DLLや.NET標準ライブラリ内部のコードは出力しません。既存の参照DLLと、除外したdesigner等の生成コードを利用する前提で、必要な手書きコードを抽出します。複数言語・複数プロジェクトをまとめたTXT単体をコンパイルするものではありません。

## 行数

CSVはUTF-8 BOM付きです。列は次のとおりです。

| 列 | 内容 |
|---|---|
| 画面 | ソリューションからの相対パス |
| 行数 | `--line-mode` に従う値 |
| 空行コメント込み行数 | 保持した元ソースの物理行数 |
| 空行コメント除外行数 | コード・画面定義のある元ソース行数 |
| ASPX等行数 / C#行数 / CSS行数 | `--line-mode` に従う内訳 |
| ファイル数 | 出力したソースの数 |
| 状態 | 完了 / 要確認 / 失敗 |
| 確認事項 | 参照先の指定が必要な箇所、ソースやプロジェクトのエラー |
| 出力テキスト | 出力フォルダからの相対パス |
| 行数設定 / 構成 / プラットフォーム | 再現のための解析条件 |

`<summary>`などのXMLコメントはTXTに保持します。codeモードの行数からは除き、physicalモードでは数えます。コードとコメントが同じ行にある場合は1行です。宣言や波括弧だけの行もコード行として数えます。ASPX内のサーバーC#と画面定義が同じ元行にある場合はC#側に分類し、二重加算しません。XML/HTML/ASP.NETコメント、サーバーC#内のコメント、inline script/style内の通常コメントをcodeモードでは除きます。

再整形したコードの行数ではなく、元ファイルと元行番号で計測します。出力の見出し・確認事項・参照理由は行数に含めません。同じ共通処理を複数画面で使う場合は各画面に計上し、末尾に「画面別合計」と「重複除外合計」を併記します。失敗画面の主指標は空欄にし、合計は成功画面のみの部分集計とします。要確認の値も、既知の依存集合による参考値です。

## 動的参照・DLLソースの補足JSON

`samples/Demo/bindings.json` がサンプルです。キーの大文字・小文字は例に合わせてください。

```json
{
  "TypeMappings": {
    "MyApp.IOrderService": ["MyApp.OrderService"]
  },
  "Members": {
    "M:MyApp.Search.Page_Load(System.Object,System.EventArgs)": [
      "M:MyApp.OrderService.Search",
      "P:MyApp.CustomerDto.Name"
    ]
  },
  "PreserveTypes": ["MyApp.CustomerDto"],
  "AssemblySources": {
    "MyApp.Business": "../Business/Business.csproj"
  },
  "PageFiles": {
    "Web/Search.aspx": ["~/Site.master"]
  }
}
```

- `TypeMappings`: DIやインターフェース呼び出しで使う実装型の候補。複数の実装が必要なら配列に追加します。
- `Members`: 呼び出し元メンバーに追加する依存先。RoslynのドキュメントID（`M:`メソッド、`P:`プロパティ、`T:`型など）またはTXTに表示されるC#シグネチャで指定します。オーバーロードは引数型を含めて指定してください。実行時に決まる参照の許可候補を列挙する想定です。
- `PreserveTypes`: バインド・変換等の都合でデータメンバーをまとめて残す自作DTOの型。publicの非staticプロパティ・フィールド、およびDataMember/JsonProperty/JsonInclude指定を保守的に保持します。シリアライザーごとのIgnore属性や独自設定による削減は行いません。
- `AssemblySources`: ソリューションに含まれない自作DLLのソースプロジェクトを追加読込します。パスは補足JSONの位置を基準にします。DLLのアセンブリ名とメンバーのドキュメントIDでソースへ対応付けるため、解析対象DLLと同じ版のソースを指定してください。
- `PageFiles`: 動的に切り替わるマスター等の候補。キーはソリューションまたはWebプロジェクトからの画面相対パス。値はWebルートからの `~/` パス、または画面からの相対パスです。

補足設定を渡しても、対象アプリの任意コードを実行して参照先を探すことはありません。`Members`を指定したメンバー内の動的呼び出しは、指定した依存先で補完したものとして扱います。そのメンバーに複数の動的参照がある場合は全候補の指定が必要です。

## 解析対象と範囲

- `@Page`, `@Master`, `@Control`, `@Import`、CodeBehind/CodeFile/Inherits、MasterPageFile、MasterType、使用するRegister Src、Namespaceからの自作サーバーコントロールを解析します。web.configの既定マスターとコントロール・名前空間登録も参照します。
- ページ・マスター・ユーザーコントロールのライフサイクル、自動イベント接続、宣言イベント、C#でのイベント登録を入口にします。ASPX内のserver script・C#式も解析します。
- メソッド、コンストラクタ、フィールド、プロパティ、イベント、基底型、属性、型引数、型制約、暗黙の型変換・演算子・foreach/awaitの関連メソッドなどを追います。
- 未使用フィールドでも初期化に副作用があり得るため、実行される初期化処理を保持します。インターフェース実装や抽象メンバーの実装など、型の成立に必要なものも残します。
- リフレクションはtypeof、追跡できるGetType、定数の型名・メンバー名などに対応します。dynamicは初期化元・代入元から分かる型のメンバーを追います。
- DIはAddTransient/AddScoped/AddSingleton/Register/RegisterTypeの2型引数形式、Bind<T>().To<U>()、TypeMappingsを利用します。型を解決できるResolve/GetService/GetRequiredService/GetInstanceも対象です。独自登録形式はTypeMappingsで補完してください。
- バインドはDataSourceやItemType、ObjectDataSourceのメソッド戻り値と、Eval/BindやDataField等のプロパティ名を利用します。GridView等の自動列生成や名前が絞れない場合はデータメンバーをまとめて保持します。一般的なJSON/XMLシリアライザーの対象DTOも保持します。独自シリアライザーや特殊な変換設定はPreserveTypes/Membersで補完します。

これは設定した解析規則に基づく静的抽出です。入力データによる分岐の削除や、メソッド本体の文単位の削減は行いません。仮想呼び出し・インターフェース・リフレクションのオーバーロード等で複数候補が残る場合は候補を含めるため、数学的な最小集合ではありません。到達する全入力の実行結果が同じであることや、独立した抽出プロジェクトのビルド成功を保証する機能はありません。

現在の対象はC#のcsprojがあるWeb Application形式です。csprojのないWeb Site、VB、複雑なASPXの独自構文、web.configのlocation/configSourceによる指定、特殊なDI・動的生成コードなどは対応範囲外または補足設定が必要です。ASPXの解析は専用の字句パターンで行っており、ASP.NETコンパイラーの完全な代替ではありません。

終了コードは **0: 規定範囲の解析完了 / 1: 失敗 / 2: 引数エラー / 3: 確認事項あり** です。`完了`は、この規定範囲で検出されたエラー・未特定参照がないという意味です。

## サンプルと検証

`samples/Demo` は従来形式の.NET Framework 4.8プロジェクト2つ（Web / Business）です。画面、マスター、ユーザーコントロール、DI、リフレクション、dynamic、DTO、型付きDataSet相当の生成partialコードを含みます。対象アプリ自体を起動する必要はありません。

```powershell
& '.\src\ScreenSteps\bin\Release\net481\ScreenSteps.exe' `
  --solution '.\samples\Demo\Demo.sln' --page '.\samples\Demo\Web\Search.aspx' --out '.\result'

dotnet build .\tests\ScreenSteps.Tests\ScreenSteps.Tests.csproj -c Release
& '.\tests\ScreenSteps.Tests\bin\Release\net481\ScreenSteps.Tests.exe' '.'
```

テストは参照コードの保持・未使用コードの除外・summary保持・行数一致・マスターと生成partialへの追跡・DI/動的参照・各オプション・画面間の共有コード集計を検証するコンソール実行形式です。
