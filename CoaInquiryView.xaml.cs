using System;
using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using UserControl = System.Windows.Controls.UserControl;

namespace QCS
{
    public partial class CoaInquiryView : UserControl
    {
        public CoaInquiryView()
        {
            InitializeComponent();
            Loaded += (_, _) => Search();
        }

        private static DataTable Read(string sql, string parameter, string value)
        {
            using var connection = DatabaseManager.OpenConnection("coa");
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue(parameter, value);
            using var reader = command.ExecuteReader();
            var result = new DataTable();
            result.Load(reader);
            return result;
        }

        private void Search_Click(object sender, RoutedEventArgs e) => Search();

        private void SearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Enter) Search();
        }

        private void Search()
        {
            try
            {
                var rows = Read(@"SELECT coa_no AS 'CoA 번호', coa_customer AS '고객',
coa_proj_name AS '프로젝트명', coa_proj_no AS '프로젝트 번호', coa_reg_date AS '등록일'
FROM coa_mstr
WHERE $term = '' OR INSTR(LOWER(coa_no), LOWER($term)) > 0
    OR INSTR(LOWER(coa_customer), LOWER($term)) > 0
    OR INSTR(LOWER(coa_proj_name), LOWER($term)) > 0
    OR INSTR(LOWER(coa_proj_no), LOWER($term)) > 0
    OR EXISTS (SELECT 1 FROM coad_det WHERE coad_no = coa_no AND INSTR(LOWER(coad_batch), LOWER($term)) > 0)
ORDER BY coa_reg_date DESC, coa_no DESC", "$term", SearchBox.Text.Trim());
                StatusText.Text = $"CoA {rows.Rows.Count:N0}건";
                Certificates.ItemsSource = rows.DefaultView;
                Certificates.SelectedIndex = rows.Rows.Count > 0 ? 0 : -1;
            }
            catch (Exception ex)
            {
                Certificates.ItemsSource = CertificateLines.ItemsSource = null;
                StatusText.Text = "CoA 조회 실패: " + ex.Message;
            }
        }

        private void Certificates_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            CertificateLines.ItemsSource = null;
            if (Certificates.SelectedItem is not DataRowView row) return;
            try
            {
                CertificateLines.ItemsSource = Read(@"SELECT coad_line AS '순번', coad_part AS '품목코드',
coad_desc1 AS '품목명', coad_batch AS '배치 번호', coad_color_code AS '색상코드',
coad_qty AS '수량', coad_ltqty AS '환산 수량', coad_mf_date AS '제조일', coad_exp_date AS '유효기간'
FROM coad_det WHERE coad_no = $number ORDER BY coad_line", "$number",
                    Convert.ToString(row["CoA 번호"]) ?? "").DefaultView;
            }
            catch (Exception ex)
            {
                StatusText.Text = "CoA 상세 조회 실패: " + ex.Message;
            }
        }
    }
}
