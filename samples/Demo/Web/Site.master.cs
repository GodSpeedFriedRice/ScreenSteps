using System;
using Demo.Business;
namespace Demo.Web
{
    public partial class Site : System.Web.UI.MasterPage
    {
        /// <summary>マスターページの処理。</summary>
        protected void Page_Load(object sender, EventArgs e) { Page.Title = MasterHelper.Title(); }
        public void UnusedMasterMethod() { }
    }
}
