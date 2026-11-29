using System;
using Demo.Business;
namespace Demo.Web
{
    public partial class Badge : System.Web.UI.UserControl
    {
        protected void Page_Load(object sender, EventArgs e) { var title = MasterHelper.Title(); }
    }
}
