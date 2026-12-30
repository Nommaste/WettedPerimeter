
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.ApplicationServices;

namespace CanalTools
{
    public class Commands
    {
        [CommandMethod("CANALTEST")]
        public void CanalTest()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            var editor = doc.Editor;

            var civilDoc = CivilApplication.ActiveDocument;
            var surfaces = civilDoc.GetSurfaceIds();

            editor.WriteMessage(
                "\nCanalTools loaded successfully!"
            );

            editor.WriteMessage(
                $"\nNumber of Civil 3D surfaces: {surfaces.Count}"
            );
        }
    }
}

